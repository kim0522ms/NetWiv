using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;

namespace NetWiv.Desktop.Generators;

public sealed partial class DesktopEndpointGenerator
{
    private static readonly DiagnosticDescriptor IdentityError = new("NWD005", "Invalid IPC identity contract",
        "{0}", "NetWiv.Desktop", DiagnosticSeverity.Error, true);

    private static readonly DiagnosticDescriptor DynamicField = new("NWD006", "Dynamic IPC payload",
        "Automatic IPC field selection leaves {0} unchanged. Declare a static DTO to transform its contents.",
        "NetWiv.Desktop", DiagnosticSeverity.Info, true);

    private static string Fingerprint(string schema)
    {
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes("ipc-v1\n" + schema))).Replace("-", "").ToLowerInvariant();
    }

    private sealed class Identities(byte[]? key, bool arguments, bool allFields)
    {
        public SortedDictionary<string, string> Commands { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Events { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
        public bool Automatic => arguments || allFields;
        public SortedDictionary<string, string> LogicalKeys { get; } = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, string> automaticFields = new(StringComparer.Ordinal);
        private readonly HashSet<string> used = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> namedFields = new(StringComparer.Ordinal);

        public string Map(SortedDictionary<string, string> table, string name, string? namedValue = null, string? scope = null)
        {
            if (namedValue is not null)
            {
                if (namedFields.TryGetValue(name, out var previous) && previous != namedValue)
                    throw new InvalidOperationException("An IpcField identifier maps to different named JSON keys.");
                namedFields[name] = namedValue;
            }
            if (table.TryGetValue(name, out var existing)) return existing;
            var value = namedValue ?? name;
            if (key is not null)
            {
                var domain = scope ?? (table == Commands ? "command" : table == Events ? "event" : "field");
                using var hmac = new HMACSHA256(key);
                var bytes = hmac.ComputeHash(Encoding.UTF8.GetBytes("ipc-v1\0" + domain + "\0" + name));
                value = Convert.ToBase64String(bytes, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (!used.Add(value)) throw new InvalidOperationException("Opaque IPC identifier collision.");
            }
            table.Add(name, value);
            return value;
        }

        public string AutomaticField(string name) => Map(automaticFields, name, scope: "auto-field");

        public bool Collides(string name) => used.Contains(name);

        // Encode punctuation injectively. Reserve the prefix and the enclosing type name.
        private static string Member(string name, string owner) =>
            name != owner && !name.StartsWith("__ipc_", StringComparison.Ordinal) &&
            name.Length != 0 && name.Length <= 256 && (name[0] == '_' || char.IsLetter(name[0])) &&
            name.All(c => c == '_' || c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
                ? name : "__ipc_" + BitConverter.ToString(Encoding.UTF8.GetBytes(name)).Replace("-", "");

        public void EmitReferences(StringBuilder source, string fingerprint)
        {
            source.Append("    public const string ContractFingerprint = ").Append(Literal(fingerprint)).AppendLine(";");
            source.AppendLine("    public static void RequireContract(string? fingerprint) { if (!global::System.String.Equals(fingerprint, ContractFingerprint, global::System.StringComparison.Ordinal)) throw new global::System.InvalidOperationException(\"IPC contract mismatch. Reload the application.\"); }");
            Emit("Commands", Commands);
            Emit("Events", Events);
            Emit("Fields", Fields);
            void Emit(string owner, SortedDictionary<string, string> table)
            {
                source.Append("    public static class ").AppendLine(owner).AppendLine("    {");
                foreach (var pair in table)
                    source.Append("        public const string @").Append(Member(pair.Key, owner)).Append(" = ").Append(Literal(pair.Value)).AppendLine(";");
                source.AppendLine("    }");
            }
        }

        public void EmitTypescript(StringBuilder source, string fingerprint)
        {
            if (Automatic)
                source.AppendLine("(() => { throw new Error('Opaque IPC payloads require the NetWiv Vite transform.'); })();");
            source.Append("export const contractFingerprint = ").Append(Json(fingerprint)).AppendLine(";");
            source.AppendLine("export function requireContract(value: unknown): void { if (value !== contractFingerprint) throw new Error('IPC contract mismatch. Reload the application.'); }");
            Emit("commandIds", Commands);
            Emit("eventIds", Events);
            Emit("fieldIds", Fields);
            void Emit(string name, SortedDictionary<string, string> table)
            {
                source.Append("export const ").Append(name).AppendLine(" = Object.freeze({");
                foreach (var pair in table)
                {
                    // Vite substitutes the wire ID. Type inference sees the same
                    // literal as the corresponding logical interface member.
                    var value = Automatic && table == Events ? pair.Key :
                        allFields && table == Fields ? namedFields[pair.Key] : pair.Value;
                    source.Append("  [").Append(Json(pair.Key)).Append("]: ").Append(Json(value)).AppendLine(",");
                }
                source.AppendLine("} as const);");
            }
        }

        public string KeyMap => "{" + string.Join(",", LogicalKeys.Select(kv => Json(kv.Key) + ":" + Json(kv.Value))) + "}";

        public string Manifest(string fingerprint, string typescript, List<Endpoint> endpoints)
        {
            static string Table(SortedDictionary<string, string> items) =>
                "{" + string.Join(",", items.Select(kv => Json(kv.Key) + ":" + Json(kv.Value))) + "}";
            var extra = Automatic ? ",\"logicalKeys\":" + KeyMap +
                ",\"arguments\":{" + string.Join(",", endpoints.Where(e => e.WireArguments.Count != 0)
                    .Select(e => Json(e.Id) + ":" + Table(e.WireArguments))) + "}" : "";
            return "{\"version\":" + (Automatic ? "2" : "1") + ",\"opaque\":" + (key is null ? "false" : "true") + ",\"fingerprint\":" + Json(fingerprint) +
                ",\"moduleHash\":" + Json(Fingerprint(typescript)) + ",\"commands\":" + Table(Commands) + ",\"commandMembers\":" +
                Table(new SortedDictionary<string, string>(Commands.Keys.ToDictionary(k => k, k => Member(k, "Commands")), StringComparer.Ordinal)) +
                ",\"events\":" + Table(Events) + ",\"fields\":" + Table(Fields) + extra + "}";
        }
    }

    private sealed partial class Codecs
    {
        // Presets use STJ metadata, including nested types. Resolve a fresh graph
        // against copied options; never rename properties on Context.Default.
        private void EmitIpcOptions(StringBuilder source)
        {
            source.AppendLine("    private static readonly global::System.Text.Json.JsonSerializerOptions Options = CreateIpcOptions();")
                .AppendLine("    private static global::System.Text.Json.JsonSerializerOptions CreateIpcOptions()")
                .AppendLine("    {")
                .Append("        var context = ").Append(Type(Context!)).AppendLine(".Default;")
                .AppendLine("        var options = new global::System.Text.Json.JsonSerializerOptions(context.Options);")
                .AppendLine("        options.TypeInfoResolver = global::System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.WithAddedModifier(context, static info =>")
                .AppendLine("        {");
            foreach (var model in Types.Where(model => model.Properties.Any(p => p.ContextName is not null)))
            {
                source.Append("            if (info.Type == typeof(").Append(Type(model.Symbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated))).AppendLine("))")
                    .AppendLine("            {")
                    .AppendLine("                foreach (var property in info.Properties)")
                    .AppendLine("                    switch (property.Name)")
                    .AppendLine("                    {");
                foreach (var property in model.Properties.Where(p => p.ContextName is not null))
                    source.Append("                        case ").Append(Literal(property.ContextName!)).Append(": property.Name = ")
                        .Append(Literal(property.JsonName)).AppendLine("; break;");
                source.AppendLine("                    }")
                    .AppendLine("                return;")
                    .AppendLine("            }");
            }
            source.AppendLine("        });")
                .AppendLine("        options.MakeReadOnly();")
                .AppendLine("        return options;")
                .AppendLine("    }");
        }
    }

    private static Identities? BindIdentities(SourceProductionContext output, bool opaque, bool arguments, bool allFields, ImmutableArray<string> seeds,
        List<Endpoint> endpoints, List<EventModel> events, List<Codecs> codecs)
    {
        try
        {
            byte[]? key = null;
            if (opaque)
            {
                if (seeds.Length != 1 || seeds[0].Length != 44 || (key = Convert.FromBase64String(seeds[0])).Length != 32)
                    throw new InvalidOperationException("Opaque IPC requires one ipc.seed with 32 random bytes encoded as Base64.");
            }
            var ids = new Identities(key, arguments, allFields);
            foreach (var e in endpoints)
            {
                e.WireId = ids.Map(ids.Commands, e.Id);
                if (!arguments || !e.Named) continue;
                foreach (var parameter in e.Args)
                {
                    var wire = ids.Map(e.WireArguments, parameter.Name, scope: "argument\0" + e.WireId);
                    ids.LogicalKeys.Add(wire, parameter.Name);
                }
            }
            foreach (var e in events) e.WireName = ids.Map(ids.Events, e.Name);
            foreach (var codec in codecs)
            foreach (var type in codec.Types)
            {
                if (allFields && (type.Kind == "json" || type.Extension is not null))
                    output.ReportDiagnostic(Diagnostic.Create(DynamicField, type.Symbol.Locations.FirstOrDefault(),
                        type.Extension is null ? type.Symbol.ToDisplayString() : "extension-data DTO " + type.Symbol.ToDisplayString()));
                foreach (var field in type.Properties)
                {
                    var attribute = field.Symbol.GetAttributes().FirstOrDefault(a =>
                        a.AttributeClass?.ToDisplayString() == "NetWiv.Desktop.IpcFieldAttribute");
                    var excluded = field.Symbol.GetAttributes().Any(a =>
                        a.AttributeClass?.ToDisplayString() == "NetWiv.Desktop.IpcFieldIgnoreAttribute");
                    if (excluded && attribute is not null)
                        throw new InvalidOperationException("IpcField and IpcFieldIgnore cannot be combined.");
                    if (attribute is null && (!allFields || excluded || field.Ignore == 1 || type.Extension is not null)) continue;
                    var name = attribute is null || attribute.ConstructorArguments.Length == 0 ? field.JsonName : attribute.ConstructorArguments[0].Value as string;
                    if (name is null || string.IsNullOrWhiteSpace(name) || name.Length > 256 || name.Contains('\0') || !ValidUnicode(name))
                        throw new InvalidOperationException("IpcField requires an identifier of 1 to 256 characters.");
                    if (opaque && (field.Extension || field.Ignore == 1 || type.Extension is not null || field.JsonName.Length is 0 or > 256))
                        throw new InvalidOperationException("IpcField requires a visible DTO member without extension data and a JSON key of 1 to 256 characters.");
                    if (opaque && field.Preset) field.ContextName = field.JsonName;
                    var original = field.JsonName;
                    field.JsonName = attribute is null ? ids.AutomaticField(original) : ids.Map(ids.Fields, name, original);
                    if (allFields)
                    {
                        field.LogicalName = original;
                        ids.LogicalKeys[field.JsonName] = original;
                    }
                }
                if (opaque && type.Properties.Where(p => p.Ignore != 1).GroupBy(p => p.JsonName, codec.NameComparer).Any(g => g.Count() > 1))
                    throw new InvalidOperationException("An opaque field collides with another JSON property.");
            }
            if (ids.Commands.Keys.Concat(ids.Events.Keys).Concat(ids.Fields.Keys).Concat(ids.LogicalKeys.Values).Any(ids.Collides))
                throw new InvalidOperationException("A generated identifier collides with an original name.");
            return ids;
        }
        catch (Exception error) when (error is FormatException or InvalidOperationException)
        {
            output.ReportDiagnostic(Diagnostic.Create(IdentityError, Location.None,
                error is FormatException ? "Invalid Base64 in ipc.seed." : error.Message));
            return null;
        }
    }
}
