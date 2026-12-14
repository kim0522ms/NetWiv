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

    private static string Fingerprint(string schema)
    {
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes("ipc-v1\n" + schema))).Replace("-", "").ToLowerInvariant();
    }

    private sealed class Identities(byte[]? key)
    {
        public SortedDictionary<string, string> Commands { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Events { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
        private readonly HashSet<string> used = new(StringComparer.Ordinal);

        public string Map(SortedDictionary<string, string> table, string name)
        {
            if (table.TryGetValue(name, out var existing)) return existing;
            var value = name;
            if (key is not null)
            {
                var domain = table == Commands ? "command" : table == Events ? "event" : "field";
                using var hmac = new HMACSHA256(key);
                var bytes = hmac.ComputeHash(Encoding.UTF8.GetBytes("ipc-v1\0" + domain + "\0" + name));
                value = Convert.ToBase64String(bytes, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (!used.Add(value)) throw new InvalidOperationException("Opaque IPC identifier collision.");
            }
            table.Add(name, value);
            return value;
        }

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
            source.Append("export const contractFingerprint = ").Append(Json(fingerprint)).AppendLine(";");
            source.AppendLine("export function requireContract(value: unknown): void { if (value !== contractFingerprint) throw new Error('IPC contract mismatch. Reload the application.'); }");
            Emit("commandIds", Commands);
            Emit("eventIds", Events);
            Emit("fieldIds", Fields);
            void Emit(string name, SortedDictionary<string, string> table)
            {
                source.Append("export const ").Append(name).AppendLine(" = Object.freeze({");
                foreach (var pair in table)
                    source.Append("  [").Append(Json(pair.Key)).Append("]: ").Append(Json(pair.Value)).AppendLine(",");
                source.AppendLine("} as const);");
            }
        }

        public string Manifest(string fingerprint, string typescript)
        {
            static string Table(SortedDictionary<string, string> items) =>
                "{" + string.Join(",", items.Select(kv => Json(kv.Key) + ":" + Json(kv.Value))) + "}";
            return "{\"version\":1,\"opaque\":" + (key is null ? "false" : "true") + ",\"fingerprint\":" + Json(fingerprint) +
                ",\"moduleHash\":" + Json(Fingerprint(typescript)) + ",\"commands\":" + Table(Commands) + ",\"commandMembers\":" +
                Table(new SortedDictionary<string, string>(Commands.Keys.ToDictionary(k => k, k => Member(k, "Commands")), StringComparer.Ordinal)) +
                ",\"events\":" + Table(Events) + ",\"fields\":" + Table(Fields) + "}";
        }
    }

    private static Identities? BindIdentities(SourceProductionContext output, bool opaque, ImmutableArray<string> seeds,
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
            var ids = new Identities(key);
            foreach (var e in endpoints) e.WireId = ids.Map(ids.Commands, e.Id);
            foreach (var e in events) e.WireName = ids.Map(ids.Events, e.Name);
            foreach (var codec in codecs)
            foreach (var type in codec.Types)
            {
                foreach (var field in type.Properties.Where(p => p.Symbol.GetAttributes().Any(a =>
                    a.AttributeClass?.ToDisplayString() == "NetWiv.Desktop.IpcFieldAttribute")))
                {
                    if (opaque && (codec.Context is not null || field.Extension || field.Ignore == 1 || type.Extension is not null || field.JsonName.Length is 0 or > 256))
                        throw new InvalidOperationException("IpcField requires an independent generated DTO without extension data or shared JSON context.");
                    field.JsonName = ids.Map(ids.Fields, field.JsonName);
                }
                if (opaque && type.Properties.Where(p => p.Ignore != 1).GroupBy(p => p.JsonName, StringComparer.Ordinal).Any(g => g.Count() > 1))
                    throw new InvalidOperationException("An opaque field collides with another JSON property.");
            }
            if (ids.Commands.Keys.Concat(ids.Events.Keys).Concat(ids.Fields.Keys).Any(ids.Collides))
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
