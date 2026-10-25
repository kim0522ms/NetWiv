using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private sealed partial class Codecs
    {
        private static AttributeData? JsonAttribute(ISymbol symbol, string name) => symbol.GetAttributes().FirstOrDefault(attribute =>
            IsJsonAttribute(attribute) && attribute.AttributeClass?.Name == name);
        private static int? NumberAttribute(ISymbol symbol) => JsonAttribute(symbol, "JsonNumberHandlingAttribute") is { } attribute
            ? Convert.ToInt32(attribute.ConstructorArguments[0].Value, CultureInfo.InvariantCulture) : null;
        private static ITypeSymbol Unwrap(ITypeSymbol type) => type is INamedTypeSymbol nullable &&
            nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? nullable.TypeArguments[0] : type;
        private static bool Numeric(string kind) => kind is "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "long" or "ulong" or "decimal" or "Single" or "Double";
        private static bool NumericMember(ITypeSymbol type)
        {
            var kind = Kind(type);
            if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte }) return false;
            if (kind is "array" or "list" or "set" or "dictionary")
                type = type is IArrayTypeSymbol array ? array.ElementType : ((INamedTypeSymbol)type).TypeArguments[kind == "dictionary" ? 1 : 0];
            return Numeric(Kind(Unwrap(type)));
        }
        private void Qualify(ITypeSymbol type, ref int? numbers, ref bool? stringEnum)
        {
            var kind = Kind(Unwrap(type));
            numbers = Numeric(kind) || kind is "array" or "list" or "set" or "dictionary" ? numbers ?? NumberAttribute(type) ?? Policy.Numbers : null;
            if (kind == "enum") stringEnum = stringEnum ?? (JsonAttribute(Unwrap(type), "JsonConverterAttribute") is not null ? true :
                Policy.StringEnums ?? (EnumFieldsFor(Unwrap(type)).Any(field => JsonAttribute(field, "JsonStringEnumMemberNameAttribute") is not null) ? true : (bool?)null));
            // Context is a fallback at the enum leaf, not an element override.
            // Carrying it through a container would outrank the element's own converter.
            else if (kind is not ("array" or "list" or "set" or "dictionary")) stringEnum = null;
        }
        public int? MemberNumbers(WireType owner, Property property) => NumberAttribute(property.Symbol) ?? NumberAttribute(owner.Symbol) ?? Policy.Numbers;
        public bool? MemberEnum(Property property) => JsonAttribute(property.Symbol, "JsonConverterAttribute") is null ? null : true;
        private static string? ValidateMemberPolicy(Property property)
        {
            if (NumberAttribute(property.Symbol) is { } flags && (flags is < 0 or > 7 || !NumericMember(property.Type)))
                return "number handling requires valid flags on a numeric member or an adopted numeric collection";
            if (JsonAttribute(property.Symbol, "JsonConverterAttribute") is { } converter && !StringEnumConverter(converter, Unwrap(property.Type)))
                return "only the statically closed generic string enum converter is supported";
            return null;
        }
        private static bool StringEnumConverter(AttributeData attribute, ITypeSymbol type) => type.TypeKind == TypeKind.Enum &&
            attribute.ConstructorArguments.FirstOrDefault().Value is INamedTypeSymbol converter &&
            Name(converter.OriginalDefinition) == "System.Text.Json.Serialization.JsonStringEnumConverter<TEnum>" &&
            SymbolEqualityComparer.Default.Equals(converter.TypeArguments[0], type);
        private static System.Collections.Generic.IEnumerable<IFieldSymbol> EnumFieldsFor(ITypeSymbol type) =>
            ((INamedTypeSymbol)type).GetMembers().OfType<IFieldSymbol>().Where(field => field.HasConstantValue);
        private static string? ValidateEnum(WireType model)
        {
            if (!EnumFields(model).Any()) return "enums must declare at least one named value";
            if (model.Symbol.GetAttributes().Any(attribute => IsJsonAttribute(attribute) &&
                (attribute.AttributeClass?.Name != "JsonConverterAttribute" || !StringEnumConverter(attribute, model.Symbol))))
                return "enum JSON attributes require an explicit supported converter";
            if (EnumFields(model).Any(field => field.GetAttributes().Any(attribute => IsJsonAttribute(attribute) && attribute.AttributeClass?.Name != "JsonStringEnumMemberNameAttribute")))
                return "unsupported enum member JSON attributes";
            if (EnumFields(model).Any(field => JsonAttribute(field, "JsonStringEnumMemberNameAttribute") is { } rename &&
                (rename.AttributeClass!.ContainingAssembly.Name != "System.Text.Json" || rename.AttributeClass.ContainingAssembly.Identity.Version.Major < 9)))
                return "enum wire-name attributes require the target-provided modern JSON attribute";
            return null;
        }
        private static bool ConfiguredScalar(WireType model) => Numeric(model.Kind) && model.Numbers is not null || model.Kind == "enum" && model.StringEnum is not null;
        private static bool Floating(WireType model) => model.Kind is "Single" or "Double";
        private static string EnumWireName(IFieldSymbol field) => JsonAttribute(field, "JsonStringEnumMemberNameAttribute")?.ConstructorArguments[0].Value as string ?? field.Name;
        private static bool Flags(WireType model) => model.Symbol.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == "System.FlagsAttribute");
        private static string ScalarTypeScript(WireType model, bool reading)
        {
            if (model.Kind == "enum")
                return model.StringEnum is false ? "number" : reading || Flags(model) ? "string | number" :
                    string.Join(" | ", EnumFields(model).Select(field => Json(EnumWireName(field))).Distinct(StringComparer.Ordinal).Concat(new[] { "number" }));
            var flags = model.Numbers!.Value;
            if (!reading && (flags & 2) != 0) return "string";
            if (reading && (flags & 1) != 0) return "number | string";
            return Floating(model) && (flags & 4) != 0 ? "number | \"NaN\" | \"Infinity\" | \"-Infinity\"" : "number";
        }
        private static string ScalarSchema(WireType model, bool reading)
        {
            const string number = "{\"type\":\"number\"}";
            const string integer = "{\"type\":\"integer\"}";
            const string text = "{\"type\":\"string\"}";
            if (model.Kind == "enum")
            {
                if (model.StringEnum is false) return integer;
                var names = reading || Flags(model) ? text : "{\"type\":\"string\",\"enum\":[" + string.Join(",", EnumFields(model).Select(field => Json(EnumWireName(field))).Distinct(StringComparer.Ordinal)) + "]}";
                return "{\"anyOf\":[" + names + "," + integer + "]}";
            }
            var numeric = Floating(model) || model.Kind == "decimal" ? number : integer;
            var flags = model.Numbers!.Value;
            if (!reading && (flags & 2) != 0) return text;
            if (reading && (flags & 1) != 0) return "{\"anyOf\":[" + numeric + "," + text + "]}";
            return Floating(model) && (flags & 4) != 0 ? "{\"anyOf\":[" + numeric + ",{\"type\":\"string\",\"enum\":[\"NaN\",\"Infinity\",\"-Infinity\"]}]}" : numeric;
        }
        private static void EmitScalarMetadata(StringBuilder source, WireType model)
        {
            var type = Type(model.Symbol);
            var options = "ScalarOptions_" + model.Index;
            source.Append("    private static readonly global::System.Text.Json.JsonSerializerOptions ").Append(options)
                .Append(" = new() { TypeInfoResolver = global::System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(), NumberHandling = (global::System.Text.Json.Serialization.JsonNumberHandling)")
                .Append(model.Numbers ?? 0).AppendLine(" };");
            var converter = model.Kind == "enum" ? model.StringEnum is true ?
                "(global::System.Text.Json.Serialization.JsonConverter<" + type + ">)new global::System.Text.Json.Serialization.JsonStringEnumConverter<" + type + ">().CreateConverter(typeof(" + type + "), " + options + ")!" :
                "global::System.Text.Json.Serialization.Metadata.JsonMetadataServices.GetEnumConverter<" + type + ">(" + options + ")" :
                "global::System.Text.Json.Serialization.Metadata.JsonMetadataServices." + (model.Kind == "long" ? "Int64" : model.Kind == "ulong" ? "UInt64" : model.Kind == "decimal" ? "Decimal" : model.Kind) + "Converter";
            source.Append("    private static readonly global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<").Append(type).Append("> ScalarInfo_").Append(model.Index)
                .Append(" = global::System.Text.Json.Serialization.Metadata.JsonMetadataServices.CreateValueInfo<").Append(type).Append(">(").Append(options).Append(", ").Append(converter).AppendLine(");");
        }
    }
}
