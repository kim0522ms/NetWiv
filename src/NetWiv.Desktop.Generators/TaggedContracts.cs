using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private sealed class Variant(INamedTypeSymbol type, Tag[] tags)
    {
        public INamedTypeSymbol Type { get; } = type;
        public Tag[] Tags { get; } = tags;
    }

    private sealed class Tag(string name, object tag)
    {
        public string Name { get; } = name;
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

        private string? AddUnion(WireType model) => AddBranch(model, (INamedTypeSymbol)model.Symbol, Array.Empty<Tag>());

        private string? AddBranch(WireType model, INamedTypeSymbol root, Tag[] path)
        {
            if (path.Length >= 128 || model.Variants.Count >= MaxTypes) return "tagged hierarchy exceeds the contract limit";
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
            var discriminator = policy.NamedArguments.FirstOrDefault(pair => pair.Key == "TypeDiscriminatorPropertyName").Value.Value as string ?? "$type";
            if (path.Any(tag => tag.Name == discriminator) || !ValidUnicode(discriminator) || discriminator is "$id" or "$ref" or "$values")
                return "the discriminator must be valid Unicode and cannot use reserved reference metadata names";
            if (Hierarchy(root).Any(owner => NumberAttribute(owner) is < 0 or > 7)) return "invalid tagged-root number handling flags";
            if (Hierarchy(root).Any(owner => owner.GetAttributes().Any(a => IsJsonAttribute(a) && !IsPolymorphicAttribute(a) && a.AttributeClass?.Name != "JsonNumberHandlingAttribute")))
                return "custom serialization attributes on tagged roots are unsupported";
            var tags = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mapping in attributes.Where(a => a.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonDerivedTypeAttribute"))
            {
                if (mapping.ConstructorArguments.Length != 2 || mapping.ConstructorArguments[0].Value is not INamedTypeSymbol variant ||
                    mapping.ConstructorArguments[1].Value is not (string or int))
                    return "each derived type requires an explicit string or Int32 discriminator";
                var tag = mapping.ConstructorArguments[1].Value!;
                if (tag is string text && !ValidUnicode(text)) return "discriminator strings must contain valid Unicode";
                if (!Accessible(variant) || variant.IsUnboundGenericType || SymbolEqualityComparer.Default.Equals(variant, root) ||
                    !(Hierarchy(variant).Any(parent => SymbolEqualityComparer.Default.Equals(parent, root)) ||
                      variant.AllInterfaces.Any(parent => SymbolEqualityComparer.Default.Equals(parent, root))))
                    return "derived types must be accessible and assignable to the tagged root";
                if (Collection(variant)) return "tagged roots and variants must be object DTOs, not collection contracts";
                var key = new Tag(discriminator, tag);
                if (!tags.Add(key.JsonTag)) return "discriminator tags must be unique at each level";
                var keys = path.Concat(new[] { key }).ToArray();
                if (variant.GetAttributes().Any(IsPolymorphicAttribute))
                {
                    if (Policy.Preset is not null) return "nested tagging requires the independent codec";
                    if (AddBranch(model, variant, keys) is { } error) return error;
                    continue;
                }
                if (variant.TypeKind != TypeKind.Class || !variant.IsSealed || variant.IsAbstract || variant.GetAttributes().Any(IsWireConverter))
                    return "leaf variants must be sealed concrete object classes";
                if (model.Variants.Count >= MaxTypes || model.Variants.Any(existing => SymbolEqualityComparer.Default.Equals(existing.Type, variant)))
                    return "a concrete variant may have only one discriminator path within the type limit";
                model.Variants.Add(new Variant(variant, keys));
            }
            return tags.Count == 0 ? "tagged roots require at least one explicitly tagged derived type" : null;
        }

        private static bool Collection(INamedTypeSymbol type) => type.AllInterfaces.Any(contract =>
            Name(contract.OriginalDefinition) is "System.Collections.IEnumerable" or "System.Collections.Generic.IAsyncEnumerable<T>");

        public void ValidateUnions()
        {
            if (HasErrors) return;
            // A recursive variant can still be under construction when its root is first visited.
            foreach (var model in Types.Where(type => type.Kind == "union"))
                if (model.Variants.Any(variant => Model(variant.Type).Properties.Any(member => variant.Tags.Any(tag => tag.Name == member.JsonName))) &&
                    failed.Add(Type(model.Symbol)))
                    output.ReportDiagnostic(Diagnostic.Create(Dto, model.Symbol.Locations.FirstOrDefault(), model.Symbol.ToDisplayString(),
                        "the discriminator must not collide with a variant JSON member"));
        }

        public string Definition(WireType model, bool reading = true) => model.Kind == "union"
            ? "{\"oneOf\":[" + string.Join(",", model.Variants.Select(variant => ObjectDefinition(Model(variant.Type), variant.Tags, reading))) + "]}"
            : ObjectDefinition(model, null, reading);

        private string ObjectDefinition(WireType model, Tag[]? tags, bool reading)
        {
            var members = ContractMembers(model, reading);
            var names = members.Where(member => reading ? CanonicalRequired(member) : !member.OptionalOutput).Select(member => Json(member.JsonName));
            var properties = members.Select(member => Json(member.JsonName) + ":" + (reading && !member.Input ? "{}" : Schema(member.Type, reading, MemberNumbers(model, member), MemberEnum(member), member: true, nullable: member.GenericNullable)));
            if (tags is not null)
            {
                names = tags.Select(tag => Json(tag.Name)).Concat(names);
                properties = tags.Select(tag => Json(tag.Name) + ":{\"const\":" + tag.JsonTag + "}").Concat(properties);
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
            foreach (var variant in model.Variants)
            {
                var index = Index(variant.Type);
                source.Append("        if (").Append(string.Join(" && ", variant.Tags.Select((tag, depth) =>
                {
                    var local = "tag_" + index + "_" + depth;
                    return "value.TryGetProperty(" + Literal(tag.Name) + ", out var " + local + ") && " + local +
                        ".ValueKind == global::System.Text.Json.JsonValueKind." + (tag.StringTag ? "String && " + local + ".GetString() == " + tag.CodeTag :
                            "Number && " + local + ".TryGetInt32(out var n_" + local + ") && n_" + local + " == " + tag.CodeTag);
                }))).Append(") return Read_").Append(index).Append("(value, new string[] { ")
                    .Append(string.Join(", ", variant.Tags.Select(tag => Literal(tag.Name)))).AppendLine(" });");
            }
            source.AppendLine("        throw new global::System.Text.Json.JsonException(\"Unknown polymorphic discriminator.\");");
        }

        private void EmitUnionWrite(StringBuilder source, WireType model)
        {
            foreach (var variant in model.Variants)
            {
                var name = "item_" + Index(variant.Type);
                source.Append("        if (value is ").Append(Type(variant.Type)).Append(' ').Append(name).AppendLine(")\n        {");
                EmitObjectWrite(source, Model(variant.Type), name, variant, "            ");
                source.AppendLine("            return;\n        }");
            }
            source.AppendLine("        throw new global::System.Text.Json.JsonException(\"The runtime type is not a registered polymorphic variant.\");");
        }
    }
}
