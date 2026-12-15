using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private sealed partial class Codecs
    {
        private JsonPolicy Policy { get; } = JsonPolicy.Read(context);
        public StringComparer NameComparer => Policy.CaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        private string? BuildObject(WireType model)
        {
            var named = (INamedTypeSymbol)model.Symbol;
            if (NumberAttribute(named) is < 0 or > 7) return "invalid type number handling flags";
            if (!Accessible(named) || named.IsUnboundGenericType || named.IsAbstract)
                return "DTOs must be accessible, fully constructed concrete classes/records or structs";
            if (Collection(named)) return "custom collection contracts require an explicit object wire DTO";
            if (Hierarchy(named).Any(owner => owner.GetAttributes().Any(attribute => IsJsonAttribute(attribute) &&
                (SymbolEqualityComparer.Default.Equals(owner, named) || !IsPolymorphicAttribute(attribute)) && attribute.AttributeClass?.Name != "JsonNumberHandlingAttribute")))
                return "custom serialization attributes on DTO types are unsupported";
            var overrides = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var owner in Hierarchy(named))
            {
                if (owner.SpecialType == SpecialType.None && (owner.ContainingNamespace.ToDisplayString() == "System" ||
                    owner.ContainingNamespace.ToDisplayString().StartsWith("System.", StringComparison.Ordinal)))
                    return "framework inheritance requires an explicit object wire DTO";
                foreach (var member in owner.GetMembers().Where(member => !member.IsStatic && member is IPropertySymbol or IFieldSymbol))
                {
                    if (member.IsImplicitlyDeclared || overrides.Contains(member)) continue;
                    if (member is IPropertySymbol candidate)
                        for (var parent = candidate.OverriddenProperty; parent is not null; parent = parent.OverriddenProperty) overrides.Add(parent);
                    var shadowed = !names.Add(member.Name);
                    var attributes = member.GetAttributes();
                    if (Policy.Preset is not null && (NullabilityOverride(attributes) || member is IPropertySymbol accessors &&
                        (accessors.GetMethod is { } getter && NullabilityOverride(getter.GetReturnTypeAttributes()) ||
                         accessors.SetMethod is { } setter && setter.Parameters.Any(parameter => NullabilityOverride(parameter.GetAttributes())))))
                        return "preset member nullability overrides require an explicit static wire descriptor";
                    var include = attributes.Any(attribute => attribute.AttributeClass?.Name == "JsonIncludeAttribute" && IsJsonAttribute(attribute));
                    var ignore = attributes.FirstOrDefault(attribute => attribute.AttributeClass?.Name == "JsonIgnoreAttribute" && IsJsonAttribute(attribute));
                    var condition = ignore is null ? Policy.DefaultIgnore : ignore.NamedArguments.Any(pair => pair.Key == "Condition")
                        ? Convert.ToInt32(ignore.NamedArguments.First(pair => pair.Key == "Condition").Value.Value, CultureInfo.InvariantCulture) : 1;
                    if (condition is < 0 or > 5) return "the JsonIgnore condition is unsupported";
                    if (condition >= 4 && ignore?.AttributeClass?.GetMembers("Condition").OfType<IPropertySymbol>().FirstOrDefault()?.Type is INamedTypeSymbol enumType &&
                        !enumType.GetMembers(condition == 4 ? "WhenWriting" : "WhenReading").OfType<IFieldSymbol>().Any())
                        return "the target framework does not declare this directional JsonIgnore condition";
                    if (member.DeclaredAccessibility != Accessibility.Public)
                    {
                        if (include && condition != 1) return "JsonInclude members must be public";
                        continue;
                    }
                    if (member is IFieldSymbol && !include && !Policy.IncludeFields) continue;
                    if (member is IPropertySymbol { IsIndexer: true }) return "indexers require an explicit wire DTO";
                    if (include && condition != 1 && member is IPropertySymbol included &&
                        (included.GetMethod is { DeclaredAccessibility: not Accessibility.Public } || included.SetMethod is { DeclaredAccessibility: not Accessibility.Public }))
                        return "JsonInclude accessors must be public";
                    if (shadowed && condition != 1) return "hidden members require distinct wire DTOs; overridden properties are supported";
                    var jsonName = attributes.FirstOrDefault(attribute => attribute.AttributeClass?.Name == "JsonPropertyNameAttribute" && IsJsonAttribute(attribute))?
                        .ConstructorArguments.FirstOrDefault().Value as string ?? Policy.NameMember(member.Name);
                    if (!ValidUnicode(jsonName)) return "JSON property names must contain valid Unicode";
                    var property = new Property(member, jsonName) { Ignore = condition, ExplicitIgnore = ignore is not null,
                        Preset = Policy.Preset is not null, RespectConstructor = Policy.RespectConstructor,
                        Extension = attributes.Any(attribute => attribute.AttributeClass?.Name == "JsonExtensionDataAttribute" && IsJsonAttribute(attribute)),
                        JsonRequired = attributes.Any(attribute => attribute.AttributeClass?.Name == "JsonRequiredAttribute" && IsJsonAttribute(attribute)) };
                    if (member is IFieldSymbol { IsReadOnly: true } && include && ignore is null && Policy.IgnoreReadOnlyFields && !ReadOnlyCollection(property.Type))
                        return "IgnoreReadOnlyFields with a readonly scalar JsonInclude field has ambiguous source-generated metadata; use IncludeFields = true without JsonInclude or an explicit member JsonIgnore condition";
                    property.SuppressOutput = ReadOnlySuppressed(property);
                    property.SuppressInput = Policy.Preset is not null && !property.CanGet && ReadOnlyCollection(property.Type);
                    var originalType = member.OriginalDefinition is IPropertySymbol originalProperty ? originalProperty.Type : ((IFieldSymbol)member.OriginalDefinition).Type;
                    property.GenericNullable = Policy.Preset is not null && originalType is ITypeParameterSymbol parameter &&
                        !parameter.HasNotNullConstraint && !parameter.HasValueTypeConstraint &&
                        !(parameter.HasReferenceTypeConstraint && parameter.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.NotAnnotated) &&
                        !parameter.ConstraintTypes.Any(constraint => constraint.IsReferenceType && constraint.NullableAnnotation == NullableAnnotation.NotAnnotated);
                    property.UnsupportedSerialization = condition != 1 && attributes.Any(attribute => IsJsonAttribute(attribute) && attribute.AttributeClass?.Name is not
                        ("JsonPropertyNameAttribute" or "JsonIncludeAttribute" or "JsonIgnoreAttribute" or "JsonExtensionDataAttribute" or "JsonRequiredAttribute" or "JsonNumberHandlingAttribute" or "JsonConverterAttribute"));
                    if (condition != 1 && model.Properties.Any(existing => existing.Ignore != 1 &&
                        string.Equals(existing.JsonName, jsonName, Policy.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && !existing.Extension && !property.Extension))
                        return "JSON property names must be unique";
                    model.Properties.Add(property);
                }
            }
            var constructors = named.InstanceConstructors.Where(Accessible).Where(constructor => constructor.Parameters.All(parameter =>
                parameter.RefKind == RefKind.None && model.Properties.Count(property => string.Equals(property.Symbol.Name, parameter.Name, StringComparison.OrdinalIgnoreCase) &&
                    SymbolEqualityComparer.IncludeNullability.Equals(property.Type, parameter.Type)) == 1))
                .OrderByDescending(constructor => constructor.Parameters.Length).ThenBy(constructor => constructor.ToDisplayString(), StringComparer.Ordinal).ToArray();
            var marked = named.InstanceConstructors.Where(constructor => constructor.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonConstructorAttribute")).ToArray();
            model.Constructor = marked.Length == 0 ? constructors.FirstOrDefault() : marked.Length == 1
                ? constructors.FirstOrDefault(constructor => SymbolEqualityComparer.Default.Equals(constructor, marked[0])) : null;
            if (Policy.Preset is not null && marked.Length == 0)
            {
                var publicConstructors = constructors.Where(constructor => constructor.DeclaredAccessibility == Accessibility.Public).ToArray();
                model.Constructor = publicConstructors.FirstOrDefault(constructor => constructor.Parameters.Length == 0) ??
                    (publicConstructors.Length == 1 ? publicConstructors[0] : null);
            }
            if (Policy.Preset is not null && model.Constructor?.Parameters.Any(parameter => NullabilityOverride(parameter.GetAttributes())) is true)
                return "preset constructor nullability overrides require an explicit static wire descriptor";
            foreach (var property in model.Properties)
            {
                property.Parameter = model.Constructor?.Parameters.FirstOrDefault(parameter => string.Equals(parameter.Name, property.Symbol.Name, StringComparison.OrdinalIgnoreCase));
                if (Policy.Preset is not null && model.Constructor?.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute") is true)
                    property.RequiredMember = false;
            }
            var extensions = model.Properties.Where(property => property.Extension && property.Ignore != 1).ToArray();
            if (extensions.Length > 1) return "a DTO may have only one extension data member";
            if (extensions.Length == 1)
            {
                var extension = extensions[0];
                if (Policy.Preset is not null)
                    return "preset extension data may overwrite declared output names after duplicate-key collapse; use the independent codec or manual static metadata with an explicit frontend descriptor";
                if (extension.Type is not INamedTypeSymbol dictionary || Name(dictionary.OriginalDefinition) is not
                    ("System.Collections.Generic.Dictionary<TKey, TValue>" or "System.Collections.Generic.IDictionary<TKey, TValue>") ||
                    dictionary.TypeArguments[0].SpecialType != SpecialType.System_String || Name(dictionary.TypeArguments[1]) != "System.Text.Json.JsonElement" ||
                    extension.Required || extension.JsonRequired || extension.Parameter is not null ||
                    JsonAttribute(extension.Symbol, "JsonConverterAttribute") is not null || NumberAttribute(extension.Symbol) is not null)
                    return "extension data requires a non-required, non-constructor-bound string/JsonElement dictionary";
            }
            return null;
        }

        private static bool NullabilityOverride(IEnumerable<AttributeData> attributes) => attributes.Any(attribute =>
            attribute.AttributeClass?.ContainingNamespace.ToDisplayString() == "System.Diagnostics.CodeAnalysis" &&
            attribute.AttributeClass.Name is "AllowNullAttribute" or "DisallowNullAttribute" or "MaybeNullAttribute" or "NotNullAttribute");

        private bool ReadOnlySuppressed(Property property)
        {
            if (property.ExplicitIgnore || property.CanSet || !property.CanGet) return false;
            var ignore = property.Symbol is IPropertySymbol ? Policy.IgnoreReadOnlyProperties : Policy.IgnoreReadOnlyFields;
            if (!ignore) return false;
            return !ReadOnlyCollection(property.Type);
        }

        private static bool ReadOnlyCollection(ITypeSymbol type)
        {
            // STJ treats strings and byte arrays as scalar values, not collection converters.
            if (type.SpecialType == SpecialType.System_String || type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte }) return false;
            return Kind(type) is "array" or "list" or "set" or "dictionary" || type is INamedTypeSymbol named && Collection(named);
        }

        private string? RequireDirection(WireType model, bool reading)
        {
            if (model.Kind == "converted")
                return Add(model.Element!, reading) ? null : "the declared converter wire type is unsupported";
            if (model.Element is not null) return Add(model.Element, reading, model.Numbers, model.StringEnum) ? null : "its element type is unsupported";
            if (model.Kind == "union")
                return model.Variants.All(variant => Add(variant.Type, reading)) ? null : "a tagged variant has an unsupported directional contract";
            if (model.Kind != "object") return null;
            if (reading && model.Constructor is null) return "provide an accessible constructor whose parameters match DTO members";
            if (Policy.Preset is null && reading && model.Symbol is INamedTypeSymbol generic && model.Properties.Any(property =>
                NeedsInitSetter(property) && (generic.IsGenericType || ((IPropertySymbol)property.Symbol).SetMethod!.ContainingType.IsGenericType)))
            {
                if (generic.TypeKind != TypeKind.Class || generic.ContainingType is not null || !generic.OriginalDefinition.DeclaringSyntaxReferences.Any(reference =>
                    reference.GetSyntax() is TypeDeclarationSyntax declaration && declaration.Modifiers.Any(SyntaxKind.PartialKeyword)))
                {
                    var setters = model.Properties.Where(NeedsInitSetter).ToArray();
                    // Keep small initializer switches. Larger shapes use one statically typed setter per member.
                    model.InitBranches = setters.Length <= 4 && !setters.Any(property => property.Extension);
                }
                else model.PartialConstructor = true;
            }
            foreach (var property in model.Properties)
            {
                if (!(reading ? property.Input : property.Output)) continue;
                if (property.UnsupportedSerialization) return "the member has an unsupported serialization attribute in this direction";
                if (property.Extension)
                {
                    if (reading && !property.CanGet) return "input extension data requires a public readable dictionary member";
                    continue;
                }
                if (!reading && property.Ignore == 3 && property.ExplicitIgnore && !property.Type.IsReferenceType &&
                    !(property.Type is INamedTypeSymbol nullable && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T))
                    return "WhenWritingNull requires a reference or nullable member";
                if (ValidateMemberPolicy(property) is { } policyError) return policyError;
                if (!Add(property.Type, reading, MemberNumbers(model, property), MemberEnum(property))) return "a member type is unsupported in this direction";
            }
            return null;
        }

        private static string DefaultArgument(Property property) => property.Parameter is { HasExplicitDefaultValue: true } parameter && parameter.ExplicitDefaultValue is { } value
            ? "(" + Type(property.Type) + ")(" + Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatPrimitive(value, true, false) + ")" : "default!";

        private static string SetterCall(WireType model, Property property, string value) =>
            property.Symbol is IPropertySymbol { SetMethod.IsInitOnly: true }
                ? "Set_" + model.Index + "_" + model.Properties.IndexOf(property) + "(" + (model.Symbol.IsValueType ? "ref " : "") + "result, " + value + ");"
                : "result.@" + property.Symbol.Name + " = " + value + ";";

        internal static bool NeedsInitSetter(Property property) => property.Input && property.Parameter is null && !property.Required &&
            property.Symbol is IPropertySymbol { SetMethod.IsInitOnly: true };

        internal string ConstructorTag(WireType model) => "__NetWivInit_" + Group + "_" + model.Index;

        private void EmitInitSetters(StringBuilder source, WireType model)
        {
            if (!model.InputUsed || model.Kind != "object" || model.PartialConstructor || model.InitBranches) return;
            foreach (var property in model.Properties.Where(NeedsInitSetter))
            {
                var method = ((IPropertySymbol)property.Symbol).SetMethod!;
                if (method.ContainingType.IsGenericType || ((INamedTypeSymbol)model.Symbol).IsGenericType)
                {
                    // .NET 8 UnsafeAccessor cannot bind generic declaring types. The constant typeof
                    // and setter name let the trimmer retain just the known public method.
                    var owner = Type(method.ContainingType.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
                    var name = "Set_" + model.Index + "_" + model.Properties.IndexOf(property);
                    source.Append("    private delegate void Setter_").Append(name).Append('(')
                        .Append(model.Symbol.IsValueType ? "ref " : "").Append(owner).Append(" target, ").Append(Type(property.Type)).AppendLine(" value);");
                    source.Append("    private static readonly Setter_").Append(name).Append(' ').Append(name)
                        .Append(" = typeof(").Append(owner).Append(").GetMethod(").Append(Literal(method.MetadataName))
                        .Append(", global::System.Reflection.BindingFlags.Instance | global::System.Reflection.BindingFlags.Public | global::System.Reflection.BindingFlags.DeclaredOnly)!.CreateDelegate<Setter_")
                        .Append(name).AppendLine(">();");
                    continue;
                }
                source.Append("    [global::System.Runtime.CompilerServices.UnsafeAccessor(global::System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = ")
                    .Append(Literal(((IPropertySymbol)property.Symbol).SetMethod!.MetadataName)).AppendLine(")]");
                source.Append("    private static extern void Set_").Append(model.Index).Append('_').Append(model.Properties.IndexOf(property)).Append('(')
                    .Append(model.Symbol.IsValueType ? "ref " : "").Append(Type(((IPropertySymbol)property.Symbol).SetMethod!.ContainingType))
                    .Append(" target, ").Append(Type(property.Type)).AppendLine(" value);");
            }
        }

        private void EmitObjectRead(StringBuilder source, WireType model)
        {
            source.AppendLine("        if (value.ValueKind != global::System.Text.Json.JsonValueKind.Object) throw new global::System.Text.Json.JsonException(\"Expected an object.\");");
            source.AppendLine("        var names = new global::System.Collections.Generic.HashSet<string>(global::System.StringComparer.Ordinal);");
            var extension = model.Extension is { Input: true } inputExtension ? inputExtension : null;
            if (extension is not null) source.AppendLine("        var extra = new global::System.Collections.Generic.Dictionary<string, global::System.Text.Json.JsonElement>(global::System.StringComparer.Ordinal);");
            source.AppendLine("        foreach (var property in value.EnumerateObject())\n        {");
            source.AppendLine("            if (!names.Add(property.Name)) throw new global::System.Text.Json.JsonException(\"Duplicate JSON property: \" + property.Name);\n            if (metadata is not null && global::System.Array.IndexOf(metadata, property.Name) >= 0) continue;");
            var known = model.Properties.Where(property => !property.Extension && property.Ignore != 1).ToArray();
            if (known.Length > 0) source.Append("            if (").Append(string.Join(" || ", known.Select(property => "property.Name == " + Literal(property.JsonName)))).AppendLine(") continue;");
            if (extension is not null) source.AppendLine("            extra.Add(property.Name, property.Value.Clone());");
            else if (Policy.DisallowUnknown) source.AppendLine("            throw new global::System.Text.Json.JsonException(\"Unknown JSON property: \" + property.Name);");
            source.AppendLine("        }");
            foreach (var property in model.Properties.Where(property => property.Input && !property.Extension))
            {
                source.Append("        var has_").Append(property.Symbol.Name).Append(" = value.TryGetProperty(").Append(Literal(property.JsonName)).Append(", out var j_").Append(property.Symbol.Name).AppendLine(");");
                if (property.RequiredInput) source.Append("        if (!has_").Append(property.Symbol.Name).Append(") throw new global::System.Text.Json.JsonException(")
                    .Append(Literal("Missing required JSON property: " + property.JsonName)).AppendLine(");");
                source.Append("        ").Append(Type(property.Type)).Append(" p_").Append(property.Symbol.Name).Append(" = has_").Append(property.Symbol.Name)
                    .Append(" ? ").Append(Read(property.Type, "j_" + property.Symbol.Name, MemberNumbers(model, property), MemberEnum(property))).Append(" : ").Append(DefaultArgument(property)).AppendLine(";");
            }
            var arguments = model.Constructor!.Parameters.Select(parameter =>
                {
                    var property = model.Properties.First(item => SymbolEqualityComparer.Default.Equals(item.Parameter, parameter));
                    return property.Input ? "p_" + property.Symbol.Name : DefaultArgument(property);
                }).ToList();
            if (model.PartialConstructor)
            {
                arguments.Insert(0, "default(global::NetWiv.Desktop.Generated." + ConstructorTag(model) + ")");
                foreach (var property in model.Properties.Where(NeedsInitSetter))
                {
                    arguments.Add(property.Extension ? "extra.Count != 0" : "has_" + property.Symbol.Name);
                    if (!property.Extension) arguments.Add("p_" + property.Symbol.Name);
                }
            }
            var creation = "new " + Type(model.Symbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated)) + "(" + string.Join(", ", arguments) + ")";
            var required = model.Properties.Where(property => property.Required && !property.Extension);
            var setters = model.InitBranches ? model.Properties.Where(NeedsInitSetter).ToArray() : Array.Empty<Property>();
            // Missing values must leave user initializers intact. Bound the number of generated branches above.
            source.Append("        var result = ");
            if (setters.Length != 0)
                source.Append('(').Append(string.Join(" | ", setters.Select((p, i) => "(has_" + p.Symbol.Name + " ? " + (1 << i) + " : 0)"))).AppendLine(") switch\n        {");
            for (int mask = 0; mask < (1 << setters.Length); mask++)
            {
                if (setters.Length != 0) source.Append("            ").Append(mask == (1 << setters.Length) - 1 ? "_" : mask.ToString()).Append(" => ");
                source.Append(creation);
                var assigned = required.Concat(setters.Where((_, i) => (mask & (1 << i)) != 0)).ToArray();
                if (assigned.Length != 0) source.Append(" { ").Append(string.Join(", ", assigned.Select(property => "@" + property.Symbol.Name + " = " + (property.Input ? "p_" + property.Symbol.Name : "default!")))).Append(" }");
                if (setters.Length != 0) source.AppendLine(",");
            }
            if (setters.Length != 0) source.Append("        }");
            source.AppendLine(";");
            foreach (var property in model.Properties.Where(property => property.Input && !property.Extension && property.Parameter is null && !property.Required && !((model.PartialConstructor || model.InitBranches) && NeedsInitSetter(property))))
                source.Append("        if (has_").Append(property.Symbol.Name).Append(") ").AppendLine(SetterCall(model, property, "p_" + property.Symbol.Name));
            if (extension is not null)
            {
                source.AppendLine("        if (extra.Count != 0)\n        {");
                source.Append("            var bag = result.@").Append(extension.Symbol.Name).AppendLine(";");
                source.AppendLine("            if (bag is null)\n            {");
                if (!extension.CanSet || model.PartialConstructor && NeedsInitSetter(extension)) source.AppendLine("                throw new global::System.Text.Json.JsonException(\"The extension dictionary is not initialized.\");");
                else
                {
                    source.AppendLine("                bag = new global::System.Collections.Generic.Dictionary<string, global::System.Text.Json.JsonElement>(global::System.StringComparer.Ordinal);");
                    source.Append("                ").AppendLine(SetterCall(model, extension, "bag"));
                }
                source.AppendLine("            }\n            foreach (var item in extra)\n            {\n                if (bag.ContainsKey(item.Key)) throw new global::System.Text.Json.JsonException(\"Duplicate extension data key.\");\n                bag.Add(item.Key, item.Value);\n            }\n        }");
            }
            source.AppendLine("        return result;");
        }

        private void EmitObjectWrite(StringBuilder source, WireType model, string value, Variant? variant, string indent)
        {
            source.Append(indent).AppendLine("writer.WriteStartObject();");
            if (variant is not null)
                foreach (var tag in variant.Tags)
                    source.Append(indent).Append("writer.Write").Append(tag.StringTag ? "String" : "Number").Append('(')
                        .Append(Literal(tag.Name)).Append(", ").Append(tag.CodeTag).AppendLine(");");
            foreach (var property in model.Properties.Where(property => property.Output && !property.Extension))
            {
                var local = "field_" + model.Properties.IndexOf(property);
                source.Append(indent).Append("var ").Append(local).Append(" = ").Append(value).Append(".@").Append(property.Symbol.Name).AppendLine(";");
                var omission = property.Ignore == 2 ? "!global::System.Collections.Generic.EqualityComparer<" + Type(property.Type) + ">.Default.Equals(" + local + ", default!)" :
                    property.Ignore == 3 && property.OptionalOutput ? local + " is not null" : null;
                if (omission is not null) source.Append(indent).Append("if (").Append(omission).AppendLine(")\n" + indent + "{");
                var memberIndent = omission is null ? indent : indent + "    ";
                source.Append(memberIndent).Append("writer.WritePropertyName(").Append(Literal(property.JsonName)).AppendLine(");");
                Write(source, property.Type, local, memberIndent, MemberNumbers(model, property), MemberEnum(property));
                if (omission is not null) source.Append(indent).AppendLine("}");
            }
            if (model.Extension is { Output: true } extension)
            {
                source.Append(indent).Append("var bag = ").Append(value).Append(".@").Append(extension.Symbol.Name).AppendLine(";");
                source.Append(indent).AppendLine("if (bag is not null)\n" + indent + "{");
                source.Append(indent).AppendLine("    var keys = new global::System.Collections.Generic.HashSet<string>(global::System.StringComparer.Ordinal);");
                source.Append(indent).AppendLine("    foreach (var item in bag)\n" + indent + "    {");
                var reserved = model.Properties.Where(property => !property.Extension && property.Ignore != 1).Select(property => "item.Key == " + Literal(property.JsonName)).ToList();
                if (variant is not null) reserved.AddRange(variant.Tags.Select(tag => "item.Key == " + Literal(tag.Name)));
                source.Append(indent).Append("        if (item.Key is null || !keys.Add(item.Key)").Append(reserved.Count == 0 ? "" : " || " + string.Join(" || ", reserved))
                    .AppendLine(") throw new global::System.Text.Json.JsonException(\"Extension data collides with a declared JSON member.\");");
                source.Append(indent).AppendLine("        if (item.Value.ValueKind == global::System.Text.Json.JsonValueKind.Undefined) throw new global::System.Text.Json.JsonException(\"Undefined extension data is unsupported.\");");
                source.Append(indent).AppendLine("        writer.WritePropertyName(item.Key);\n" + indent + "        item.Value.WriteTo(writer);\n" + indent + "    }\n" + indent + "}");
            }
            source.Append(indent).AppendLine("writer.WriteEndObject();");
        }
    }

    private static void EmitPartialConstructors(SourceProductionContext output, List<Codecs> codecs)
    {
        var entries = codecs.SelectMany(codec => codec.Types.Where(model => model.PartialConstructor).Select(model => (Codec: codec, Model: model))).ToArray();
        if (entries.Length == 0) return;
        var source = new StringBuilder("// <auto-generated />\n#nullable enable\nnamespace NetWiv.Desktop.Generated\n{\n");
        foreach (var entry in entries) source.Append("internal readonly struct ").Append(entry.Codec.ConstructorTag(entry.Model)).AppendLine(" { }");
        source.AppendLine("}");
        foreach (var group in entries.GroupBy(entry => Type(((INamedTypeSymbol)entry.Model.Symbol).OriginalDefinition), StringComparer.Ordinal))
        {
            var original = ((INamedTypeSymbol)group.First().Model.Symbol).OriginalDefinition;
            var hasNamespace = !original.ContainingNamespace.IsGlobalNamespace;
            if (hasNamespace) source.Append("namespace ").Append(original.ContainingNamespace.ToDisplayString()).AppendLine("\n{");
            source.Append(original.DeclaredAccessibility == Accessibility.Public ? "public " : "internal ").Append("partial ")
                .Append(original.IsRecord ? "record class " : "class ").Append('@').Append(original.Name);
            if (original.TypeParameters.Length != 0) source.Append('<').Append(string.Join(", ", original.TypeParameters.Select(parameter => "@" + parameter.Name))).Append('>');
            source.AppendLine();
            source.AppendLine("{");
            var implicitConstructor = group.Select(entry => entry.Model.Constructor!).FirstOrDefault(constructor => constructor.IsImplicitlyDeclared && constructor.Parameters.Length == 0);
            if (implicitConstructor is not null) source.Append(implicitConstructor.DeclaredAccessibility == Accessibility.Public ? "    public " : "    internal ")
                .Append('@').Append(original.Name).AppendLine("() { }");
            foreach (var entry in group)
            {
                var model = entry.Model;
                var constructor = model.Constructor!.OriginalDefinition;
                var parameters = new List<string> { "global::NetWiv.Desktop.Generated." + entry.Codec.ConstructorTag(model) + " marker" };
                parameters.AddRange(constructor.Parameters.Select((parameter, index) => Type(parameter.Type) + " argument_" + index));
                var members = model.Properties.Where(Codecs.NeedsInitSetter).ToArray();
                for (var index = 0; index < members.Length; index++)
                {
                    var member = OriginalMember(original, members[index]);
                    parameters.Add("bool has_" + index);
                    if (!members[index].Extension) parameters.Add(Type(member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type) + " value_" + index);
                }
                source.Append("    internal @").Append(original.Name).Append('(').Append(string.Join(", ", parameters)).Append(") : this(")
                    .Append(string.Join(", ", constructor.Parameters.Select((_, index) => "argument_" + index))).AppendLine(")\n    {");
                for (var index = 0; index < members.Length; index++)
                    source.Append("        if (has_").Append(index).Append(") this.@").Append(members[index].Symbol.Name)
                        .Append(members[index].Extension ? " ??= new global::System.Collections.Generic.Dictionary<string, global::System.Text.Json.JsonElement>(global::System.StringComparer.Ordinal);" : " = value_" + index + ";").AppendLine();
                source.AppendLine("    }");
            }
            source.AppendLine("}");
            if (hasNamespace) source.AppendLine("}");
        }
        output.AddSource("DesktopWireConstructors.g.cs", source.ToString());
    }

    private static ISymbol OriginalMember(INamedTypeSymbol original, Property property)
    {
        for (var owner = original; owner is not null; owner = owner.BaseType)
        {
            var member = owner.GetMembers(property.Symbol.Name).FirstOrDefault(item => item is IPropertySymbol or IFieldSymbol);
            if (member is not null) return member;
        }
        throw new InvalidOperationException("A generated init member must belong to the declared DTO hierarchy.");
    }
}
