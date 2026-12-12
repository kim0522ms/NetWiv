using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private sealed class Variant(INamedTypeSymbol type, object tag)
    {
        public INamedTypeSymbol Type { get; } = type;
        public string JsonTag { get; } = tag is string text ? Json(text) : ((int)tag).ToString(CultureInfo.InvariantCulture);
        public string CodeTag { get; } = tag is string text ? Literal(text) : ((int)tag).ToString(CultureInfo.InvariantCulture);
        public bool StringTag { get; } = tag is string;
    }

    private static bool IsJsonAttribute(AttributeData attribute) =>
        attribute.AttributeClass?.ContainingNamespace.ToDisplayString() == "System.Text.Json.Serialization";

    private static bool IsPolymorphicAttribute(AttributeData attribute) => attribute.AttributeClass?.ToDisplayString() is
        "System.Text.Json.Serialization.JsonPolymorphicAttribute" or "System.Text.Json.Serialization.JsonDerivedTypeAttribute";

    private sealed partial class Codecs
    {
        private static bool BoundedTypeArguments(ITypeSymbol type)
        {
            var count = 0;
            bool Visit(ITypeSymbol current)
            {
                if (++count > 128) return false;
                if (current is IArrayTypeSymbol array) return Visit(array.ElementType);
                return current is not INamedTypeSymbol named ||
                    (named.TypeArguments.All(Visit) && (named.ContainingType is null || Visit(named.ContainingType)));
            }
            return Visit(type);
        }

        private string? AddUnion(WireType model)
        {
            var root = (INamedTypeSymbol)model.Symbol;
            if (!Accessible(root) || (root.TypeKind != TypeKind.Interface && (root.TypeKind != TypeKind.Class || !root.IsAbstract)) || root.IsUnboundGenericType)
                return "tagged roots must be accessible, fully constructed abstract classes or interfaces";
            if (Collection(root)) return "tagged roots and variants must be object DTOs, not collection contracts";
            var attributes = root.GetAttributes();
            var policy = attributes.FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPolymorphicAttribute");
            if (policy is null) return "tagged roots require JsonPolymorphic and explicitly tagged JsonDerivedType declarations";
            foreach (var setting in policy.NamedArguments)
            {
                if (setting.Key == "IgnoreUnrecognizedTypeDiscriminators" && setting.Value.Value is true ||
                    setting.Key == "UnknownDerivedTypeHandling" && Convert.ToInt32(setting.Value.Value, CultureInfo.InvariantCulture) != 0)
                    return "tagged roots require strict discriminator handling without fallback";
            }
            model.Discriminator = policy.NamedArguments.FirstOrDefault(pair => pair.Key == "TypeDiscriminatorPropertyName").Value.Value as string ?? "$type";
            if (!ValidUnicode(model.Discriminator) || model.Discriminator is "$id" or "$ref" or "$values")
                return "the discriminator must be valid Unicode and cannot use reserved reference metadata names";
            if (Hierarchy(root).Any(owner => NumberAttribute(owner) is < 0 or > 7)) return "invalid tagged-root number handling flags";
            if (Hierarchy(root).Any(owner => owner.GetAttributes().Any(a => IsJsonAttribute(a) && !IsPolymorphicAttribute(a) && a.AttributeClass?.Name != "JsonNumberHandlingAttribute")))
                return "custom serialization attributes on tagged roots are unsupported";
            foreach (var mapping in attributes.Where(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonDerivedTypeAttribute"))
            {
                if (mapping.ConstructorArguments.Length != 2 || mapping.ConstructorArguments[0].Value is not INamedTypeSymbol variant ||
                    mapping.ConstructorArguments[1].Value is not (string or int))
                    return "each derived type requires an explicit string or Int32 discriminator";
                var tag = mapping.ConstructorArguments[1].Value!;
                if (tag is string text && !ValidUnicode(text)) return "discriminator strings must contain valid Unicode";
                if (!Accessible(variant) || variant.TypeKind != TypeKind.Class || !variant.IsSealed || variant.IsAbstract || variant.IsUnboundGenericType ||
                    !(Hierarchy(variant).Any(parent => SymbolEqualityComparer.Default.Equals(parent, root)) ||
                      variant.AllInterfaces.Any(parent => SymbolEqualityComparer.Default.Equals(parent, root))))
                    return "derived types must be accessible sealed concrete classes assignable to the tagged root";
                if (Collection(variant)) return "tagged roots and variants must be object DTOs, not collection contracts";
                if (variant.GetAttributes().Any(IsPolymorphicAttribute)) return "nested polymorphic variant declarations are unsupported";
                var item = new Variant(variant, tag);
                if (model.Variants.Any(existing => existing.JsonTag == item.JsonTag || SymbolEqualityComparer.Default.Equals(existing.Type, variant)))
                    return "derived types and discriminator tags must each be unique";
                model.Variants.Add(item);
            }
            return model.Variants.Count == 0 ? "tagged roots require at least one explicitly tagged derived type" : null;
        }

        private static bool Collection(INamedTypeSymbol type) => type.AllInterfaces.Any(contract =>
            Name(contract.OriginalDefinition) is "System.Collections.IEnumerable" or "System.Collections.Generic.IAsyncEnumerable<T>");

        public void ValidateUnions()
        {
            if (HasErrors) return;
            // A recursive variant can still be under construction when its root is first visited.
            foreach (var model in Types.Where(type => type.Kind == "union"))
                if (model.Variants.Any(variant => Model(variant.Type).Properties.Any(member => member.JsonName == model.Discriminator)) &&
                    failed.Add(Type(model.Symbol)))
                    output.ReportDiagnostic(Diagnostic.Create(Dto, model.Symbol.Locations.FirstOrDefault(), model.Symbol.ToDisplayString(),
                        "the discriminator must not collide with a variant JSON member"));
        }

        public string Definition(WireType model, bool reading = true) => model.Kind == "union"
            ? "{\"oneOf\":[" + string.Join(",", model.Variants.Select(variant => ObjectDefinition(Model(variant.Type), model.Discriminator, variant.JsonTag, reading))) + "]}"
            : ObjectDefinition(model, null, null, reading);

        private string ObjectDefinition(WireType model, string? discriminator, string? tag, bool reading)
        {
            var members = ContractMembers(model, reading).Where(member => member.JsonName != discriminator);
            var names = members.Where(member => reading ? CanonicalRequired(member) : !member.OptionalOutput).Select(member => Json(member.JsonName));
            var properties = members.Select(member => Json(member.JsonName) + ":" + (reading && !member.Input ? "{}" : Schema(member.Type, reading, MemberNumbers(model, member), MemberEnum(member), member: true, nullable: member.GenericNullable)));
            if (discriminator is not null)
            {
                names = new[] { Json(discriminator) }.Concat(names);
                properties = new[] { Json(discriminator) + ":{\"const\":" + tag + "}" }.Concat(properties);
            }
            var extra = model.Extension is { } extension && (reading ? extension.Input : extension.Output);
            var policy = Policy.Preset is null ? "" : ",\"x-netwiv-serializerPreset\":" + Json(Policy.Preset == 0 ? "General" : Policy.Preset == 1 ? "Web" : "Strict") +
                ",\"x-netwiv-duplicateProperties\":" + Json(Policy.AllowDuplicates ? "last-wins" : "reject") +
                ",\"x-netwiv-unmappedMembers\":" + Json(Policy.DisallowUnknown ? "reject" : "skip") +
                (reading && Policy.CaseInsensitive ? ",\"x-netwiv-propertyNameComparison\":\"ordinal-ignore-case\",\"x-netwiv-requiredCanonicalNames\":[" +
                    string.Join(",", members.Where(member => member.RequiredInput).Select(member => Json(member.JsonName))) + "]" : "");
            return "{\"type\":\"object\"" + policy + ",\"additionalProperties\":" + (extra || OpenInput(reading) ? "{}" : "false") + ",\"required\":[" + string.Join(",", names) +
                "],\"properties\":{" + string.Join(",", properties) + "}}";
        }

        private void EmitUnionRead(StringBuilder source, WireType model)
        {
            source.Append("        var tag = Property(value, ").Append(Literal(model.Discriminator!)).AppendLine(");");
            foreach (var variant in model.Variants)
            {
                source.Append("        if (tag.ValueKind == global::System.Text.Json.JsonValueKind.").Append(variant.StringTag ? "String" : "Number")
                    .Append(" && ").Append(variant.StringTag ? "tag.GetString() == " + variant.CodeTag :
                        "tag.TryGetInt32(out var tag_" + Index(variant.Type) + ") && tag_" + Index(variant.Type) + " == " + variant.CodeTag)
                    .Append(") return Read_").Append(Index(variant.Type)).Append("(value, ").Append(Literal(model.Discriminator!)).AppendLine(");");
            }
            source.AppendLine("        throw new global::System.Text.Json.JsonException(\"Unknown polymorphic discriminator.\");");
        }

        private void EmitUnionWrite(StringBuilder source, WireType model)
        {
            foreach (var variant in model.Variants)
            {
                var name = "item_" + Index(variant.Type);
                source.Append("        if (value is ").Append(Type(variant.Type)).Append(' ').Append(name).AppendLine(")\n        {");
                EmitObjectWrite(source, Model(variant.Type), name, model.Discriminator, variant, "            ");
                source.AppendLine("            return;\n        }");
            }
            source.AppendLine("        throw new global::System.Text.Json.JsonException(\"The runtime type is not a registered polymorphic variant.\");");
        }
    }
}
