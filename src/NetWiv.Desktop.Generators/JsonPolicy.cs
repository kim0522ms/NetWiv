using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private sealed class JsonPolicy
    {
        public int Naming { get; private set; } = -1;
        public bool IncludeFields { get; private set; }
        public bool IgnoreReadOnlyProperties { get; private set; }
        public bool IgnoreReadOnlyFields { get; private set; }
        public int DefaultIgnore { get; private set; }
        public bool DirectionalDefault { get; private set; }
        public int? Preset { get; private set; }
        public bool CaseInsensitive { get; private set; }
        public bool RespectNullable { get; private set; }
        public bool RespectConstructor { get; private set; }
        public bool DisallowUnknown { get; private set; } = true;
        public bool AllowDuplicates { get; private set; }
        public int? GenerationMode { get; private set; }
        public int? Numbers { get; private set; }
        public bool? StringEnums { get; private set; }
        public string? Error { get; private set; }

        public static JsonPolicy Read(INamedTypeSymbol? context)
        {
            var result = new JsonPolicy();
            if (context is null) return result;
            result.Naming = 0;
            if (!Accessible(context) || context.IsGenericType || !HierarchyContainsContext(context))
            { result.Error = "JsonContext must name an accessible non-generic JsonSerializerContext"; return result; }
            var options = context.GetAttributes().FirstOrDefault(attribute => attribute.AttributeClass?.ToDisplayString() ==
                "System.Text.Json.Serialization.JsonSourceGenerationOptionsAttribute");
            if (options is null) { result.Error = "JsonContext must declare its static JsonSourceGenerationOptions"; return result; }
            if (options.ConstructorArguments.Length > 0)
            {
                result.Preset = Convert.ToInt32(options.ConstructorArguments[0].Value, CultureInfo.InvariantCulture);
                if (options.AttributeClass?.ContainingAssembly.Name != "System.Text.Json" || result.Preset is < 0 or > 2 ||
                    result.Preset == 2 && options.ConstructorArguments[0].Type is INamedTypeSymbol defaults && !defaults.GetMembers("Strict").OfType<IFieldSymbol>().Any())
                { result.Error = "named serializer presets must be declared by the target System.Text.Json version"; return result; }
                result.Numbers = result.Preset == 1 ? 1 : 0;
                result.StringEnums = false;
                result.Naming = result.Preset == 1 ? 1 : 0;
                result.CaseInsensitive = result.Preset == 1;
                result.DisallowUnknown = result.RespectNullable = result.RespectConstructor = result.Preset == 2;
                result.AllowDuplicates = result.Preset != 2;
            }
            foreach (var option in options.NamedArguments)
            {
                switch (option.Key)
                {
                    case "IncludeFields": result.IncludeFields = option.Value.Value is true; break;
                    case "IgnoreReadOnlyProperties": result.IgnoreReadOnlyProperties = option.Value.Value is true; break;
                    case "IgnoreReadOnlyFields": result.IgnoreReadOnlyFields = option.Value.Value is true; break;
                    case "PropertyNamingPolicy":
                        result.Naming = Convert.ToInt32(option.Value.Value, CultureInfo.InvariantCulture);
                        if (result.Naming is < 0 or > 5) result.Error = "the JSON naming policy is unsupported";
                        break;
                    case "DefaultIgnoreCondition":
                        result.DefaultIgnore = Convert.ToInt32(option.Value.Value, CultureInfo.InvariantCulture);
                        if (result.DefaultIgnore is 4 or 5 && option.Value.Type is INamedTypeSymbol ignoreType &&
                            ignoreType.GetMembers(result.DefaultIgnore == 4 ? "WhenWriting" : "WhenReading").OfType<IFieldSymbol>().Any())
                        {
                            // Metadata applies these directions only to member attributes, not the global default.
                            result.DirectionalDefault = true;
                            result.DefaultIgnore = 0;
                        }
                        if (result.DefaultIgnore is not (0 or 2 or 3))
                            result.Error = "context DefaultIgnoreCondition requires a supported condition declared by the target framework";
                        break;
                    case "NumberHandling":
                        result.Numbers = Convert.ToInt32(option.Value.Value, CultureInfo.InvariantCulture);
                        if (result.Numbers is < 0 or > 7) result.Error = "invalid number handling flags";
                        break;
                    case "UseStringEnumConverter": result.StringEnums = option.Value.Value is true; break;
                    case "GenerationMode": result.GenerationMode = Convert.ToInt32(option.Value.Value, CultureInfo.InvariantCulture); break;
                    case "WriteIndented": break;
                    case "PropertyNameCaseInsensitive" when result.Preset is not null: result.CaseInsensitive = option.Value.Value is true; break;
                    case "RespectNullableAnnotations" when result.Preset is not null: result.RespectNullable = option.Value.Value is true; break;
                    case "RespectRequiredConstructorParameters" when result.Preset is not null: result.RespectConstructor = option.Value.Value is true; break;
                    case "AllowDuplicateProperties" when result.Preset is not null: result.AllowDuplicates = option.Value.Value is true; break;
                    case "UnmappedMemberHandling" when result.Preset is not null:
                        var unmapped = Convert.ToInt32(option.Value.Value, CultureInfo.InvariantCulture);
                        if (unmapped is not (0 or 1)) result.Error = "invalid unmapped member handling";
                        result.DisallowUnknown = unmapped == 1;
                        break;
                    case "PropertyNameCaseInsensitive" when option.Value.Value is false: break;
                    default: result.Error = "JSON context option '" + option.Key + "' requires an explicit supported wire mapping"; break;
                }
            }
            if ((result.IgnoreReadOnlyProperties || result.IgnoreReadOnlyFields) && result.GenerationMode != 1)
                result.Error = "read-only ignore policies require explicit GenerationMode = JsonSourceGenerationMode.Metadata; generated serialization fast paths have different member rules";
            if (result.DirectionalDefault && result.GenerationMode != 1)
                result.Error = "context directional ignore defaults require explicit GenerationMode = JsonSourceGenerationMode.Metadata; member JsonIgnore attributes provide directional omission";
            if (result.Preset is not null && result.GenerationMode != 1)
                result.Error = "named serializer presets require explicit GenerationMode = JsonSourceGenerationMode.Metadata and statically declared JsonSerializable endpoint roots";
            if (result.IgnoreReadOnlyProperties || result.IgnoreReadOnlyFields || result.DirectionalDefault || result.Preset is not null)
                foreach (var attribute in context.GetAttributes().Where(attribute => attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonSerializableAttribute"))
                    if (attribute.NamedArguments.Any(option => option.Key == "GenerationMode" && Convert.ToInt32(option.Value.Value, CultureInfo.InvariantCulture) != 1))
                        result.Error = "read-only, directional-default or preset policies require per-type JsonSerializable GenerationMode = Metadata when specified; remove Default or serialization fast-path overrides";
            return result;
        }

        private static bool HierarchyContainsContext(INamedTypeSymbol type)
        {
            for (var current = type.BaseType; current is not null; current = current.BaseType)
                if (Name(current) == "System.Text.Json.Serialization.JsonSerializerContext") return true;
            return false;
        }

        public string NameMember(string name)
        {
            if (Naming < 0) return char.ToLowerInvariant(name[0]) + name.Substring(1);
            if (Naming == 0) return name;
            if (Naming == 1)
            {
                var prefix = 0;
                while (prefix < name.Length && char.IsUpper(name[prefix])) prefix++;
                if (prefix > 1 && prefix < name.Length && name[prefix] != ' ') prefix--;
                return string.Concat(name.Select((letter, index) => index < prefix ? char.ToLowerInvariant(letter) : letter));
            }
            var separator = Naming < 4 ? '_' : '-';
            var lower = Naming is 2 or 4;
            var text = new StringBuilder();
            var previous = 0;
            for (var index = 0; index < name.Length; index++)
            {
                var letter = name[index];
                var category = char.GetUnicodeCategory(letter);
                if (category == UnicodeCategory.SpaceSeparator) { if (previous != 0) previous = 3; continue; }
                if (category == UnicodeCategory.UppercaseLetter)
                {
                    if (previous is 2 or 3 || previous == 1 && index + 1 < name.Length && char.IsLower(name[index + 1])) text.Append(separator);
                    text.Append(lower ? char.ToLowerInvariant(letter) : letter); previous = 1;
                }
                else if (category is UnicodeCategory.LowercaseLetter or UnicodeCategory.DecimalDigitNumber)
                {
                    if (previous == 3) text.Append(separator);
                    text.Append(lower ? letter : char.ToUpperInvariant(letter)); previous = 2;
                }
                else { text.Append(letter); previous = 0; }
            }
            return text.ToString();
        }
    }
}
