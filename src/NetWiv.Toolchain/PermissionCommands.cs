using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;

namespace NetWiv.Toolchain;

/// <summary>Authors explicit endpoint grants. JSON is an authoring document; an application must
/// explicitly call the compiled Apply method to install its rules before building the application.</summary>
public static class PermissionCommands
{
    private sealed record Rule(string Endpoint, string Effect, Uri? Origin);

    public static string Author(string endpoint, string effect, string origin = "local")
    {
        var rule = Validate(endpoint, effect, origin);
        return Write(writer =>
        {
            writer.WriteStartObject(); writer.WriteNumber("schemaVersion", 1); writer.WriteStartArray("rules");
            writer.WriteStartObject(); writer.WriteString("endpoint", rule.Endpoint);
            writer.WriteString("effect", rule.Effect); writer.WriteString("origin", Origin(rule)); writer.WriteEndObject();
            writer.WriteEndArray(); writer.WriteEndObject();
        });
    }

    public static string Inspect(string json, string? contractJson = null)
    {
        var rules = Parse(json);
        ValidateCatalog(rules, contractJson);
        var text = new StringBuilder("Default: deny. Explicit denial wins over allowance.\n");
        text.AppendLine(contractJson is null ? "Endpoint catalog: unchecked." : "Endpoint catalog: checked.");
        foreach (var rule in rules)
            text.Append(rule.Effect).Append(' ').Append(rule.Endpoint).Append(' ').AppendLine(Origin(rule));
        text.AppendLine("This document is not loaded automatically; explicitly call the compiled Apply method.");
        text.AppendLine("Inspection covers endpoint grants; additional host request policies can still deny calls.");
        return text.ToString();
    }

    public static string Compile(string json, string? contractJson = null)
    {
        var rules = Parse(json);
        var members = ValidateCatalog(rules, contractJson);
        var source = new StringBuilder("// Generated explicit grants. Call ApplicationPermissions.Apply(builder.Permissions) before Build().\n")
            .AppendLine("namespace NetWiv.Desktop.Generated;")
            .AppendLine("public static class ApplicationPermissions\n{\n    public static void Apply(global::NetWiv.Desktop.EndpointPermissions permissions)\n    {")
            .AppendLine("        global::System.ArgumentNullException.ThrowIfNull(permissions);");
        foreach (var rule in rules)
        {
            source.Append("        permissions.").Append(rule.Effect == "allow" ? "Allow" : "Deny")
                .Append(rule.Origin is null ? "Local(" : "Origin(").Append(members is null ? Quote(rule.Endpoint) : "DesktopEndpoints.Commands.@" + members[rule.Endpoint]);
            if (rule.Origin is not null)
                source.Append(", new global::System.Uri(").Append(Quote(rule.Origin.AbsoluteUri)).Append(", global::System.UriKind.Absolute)");
            source.AppendLine(");");
        }
        return source.AppendLine("    }\n}").ToString();
    }

    public static string Check(string json, string endpoint, string origin, string localOrigin, string? contractJson = null)
    {
        var rules = Parse(json);
        ValidateCatalog(rules, contractJson);
        ValidateEndpoint(endpoint);
        var source = ValidateOrigin(origin);
        var local = ValidateOrigin(localOrigin);
        var matches = rules.Select((rule, index) => (Rule: rule, Index: index))
            .Where(item => item.Rule.Endpoint == endpoint && SameOrigin(source, item.Rule.Origin ?? local)).ToArray();
        var denied = matches.Any(item => item.Rule.Effect == "deny");
        var allowed = !denied && matches.Any(item => item.Rule.Effect == "allow");
        return Write(writer =>
        {
            writer.WriteStartObject(); writer.WriteString("endpoint", endpoint);
            writer.WriteString("scope", "endpoint-grants");
            writer.WriteString("origin", source.AbsoluteUri); writer.WriteBoolean("allowed", allowed);
            writer.WriteString("reason", denied ? "explicit-deny" : allowed ? "allow" : "default-deny");
            writer.WriteStartArray("matchingRules"); foreach (var match in matches) writer.WriteNumberValue(match.Index);
            writer.WriteEndArray(); writer.WriteEndObject();
        });
    }

    private static Rule[] Parse(string json)
    {
        using var document = Read(json);
        var root = document.RootElement;
        Members(root, "schemaVersion", "rules");
        if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema != 1
            || !root.TryGetProperty("rules", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Permission documents require schemaVersion 1 and a rules array.");
        var result = new List<Rule>();
        foreach (var item in entries.EnumerateArray())
        {
            Members(item, "endpoint", "effect", "origin");
            result.Add(Validate(Text(item, "endpoint"), Text(item, "effect"), Text(item, "origin")));
        }
        return result.ToArray();
    }

    private static Rule Validate(string endpoint, string effect, string origin)
    {
        ValidateEndpoint(endpoint);
        if (effect is not ("allow" or "deny")) throw new InvalidDataException("A permission effect must be allow or deny.");
        var rule = new Rule(endpoint, effect, origin == "local" ? null : ValidateOrigin(origin));
        // Use the runtime's registration validation, without installing grants in any application.
        var runtime = new EndpointPermissions();
        if (rule.Origin is null)
        {
            if (effect == "allow") runtime.AllowLocal(endpoint); else runtime.DenyLocal(endpoint);
        }
        else if (effect == "allow") runtime.AllowOrigin(endpoint, rule.Origin); else runtime.DenyOrigin(endpoint, rule.Origin);
        return rule;
    }

    private static void ValidateEndpoint(string endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 256 || endpoint.Any(char.IsControl)
            || endpoint.IndexOfAny(['*', '?']) >= 0)
            throw new InvalidDataException("An endpoint must be an exact nonempty ID of at most 256 characters; wildcards and control characters are not supported.");
    }

    private static Uri ValidateOrigin(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin) || origin.Any(char.IsControl) || origin.Contains('*', StringComparison.Ordinal)
            || !Uri.TryCreate(origin, UriKind.Absolute, out var uri))
            throw new InvalidDataException("An origin must be an exact absolute origin without wildcard characters.");
        try { new EndpointPermissions().AllowOrigin("origin-validation", uri); }
        catch (ArgumentException) { throw new InvalidDataException("An origin must contain only scheme, host and optional port; no credentials, path, query or fragment."); }
        return uri;
    }

    // EndpointPermissions compares scheme, IDN host and effective port. The check command
    // applies that same tuple, including when a local rule overlaps an explicit origin rule.
    private static bool SameOrigin(Uri first, Uri second) =>
        string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(first.IdnHost, second.IdnHost, StringComparison.OrdinalIgnoreCase) && first.Port == second.Port;

    private static Dictionary<string, string>? ValidateCatalog(Rule[] rules, string? json)
    {
        if (json is null) return null;
        using var contract = Read(json);
        var root = contract.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number)
            || number != 1 && (number != 2 || !root.TryGetProperty("logicalKeys", out var keys) || keys.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("commandMembers", out var membersTable) || membersTable.ValueKind != JsonValueKind.Object))
            throw new InvalidDataException("Expected a generated endpoint catalog.");
        if (root.TryGetProperty("commandMembers", out var table) && table.ValueKind == JsonValueKind.Object)
        {
            var members = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in table.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.String || item.Value.GetString() is not { Length: > 0 } member ||
                    char.IsAsciiDigit(member[0]) || member.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
                    !members.TryAdd(item.Name, member))
                    throw new InvalidDataException("Invalid generated permission reference.");
            }
            if (rules.Any(r => !members.ContainsKey(r.Endpoint)))
                throw new InvalidDataException("Missing generated permission reference.");
            return members;
        }
        if (!root.TryGetProperty("endpoints", out var endpoints) || endpoints.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("An endpoint catalog must be a generated frontend schema with version 1 and an endpoints array.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in endpoints.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Endpoint catalog entries must be objects.");
            var id = Text(item, "id"); ValidateEndpoint(id);
            if (!ids.Add(id) || Text(item, "kind") is not ("invoke" or "stream" or "binary" or "upload" or "uploadStream" or "uploadBinary"))
                throw new InvalidDataException("Endpoint catalog IDs must be unique and use a supported endpoint kind.");
        }
        if (rules.Any(rule => !ids.Contains(rule.Endpoint)))
            throw new InvalidDataException("A permission rule names an endpoint missing from the supplied catalog.");
        return null;
    }

    private static JsonDocument Read(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > 1024 * 1024) throw new InvalidDataException("Permission inputs cannot exceed 1 MiB.");
        var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        try { UniqueMembers(document.RootElement); return document; }
        catch { document.Dispose(); throw; }
    }
    private static void UniqueMembers(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw new InvalidDataException("Duplicate JSON properties are not permitted.");
                UniqueMembers(property.Value);
            }
        }
        else if (item.ValueKind == JsonValueKind.Array)
            foreach (var child in item.EnumerateArray()) UniqueMembers(child);
    }
    private static void Members(JsonElement item, params string[] allowed)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Permission documents and rules must be objects.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in item.EnumerateObject())
            if (!seen.Add(property.Name) || !allowed.Contains(property.Name, StringComparer.Ordinal))
                throw new InvalidDataException("Permission documents cannot contain duplicate or unknown properties.");
    }
    private static string Text(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("A required permission or catalog string is missing.");
        return value.GetString()!;
    }
    private static string Origin(Rule rule) => rule.Origin?.AbsoluteUri ?? "local";
    private static string Quote(string value) => JsonSerializer.Serialize(value, PermissionJsonContext.Default.String);
    private static string Write(Action<Utf8JsonWriter> write)
    {
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true })) write(writer);
        return Encoding.UTF8.GetString(output.ToArray()) + "\n";
    }
}

[JsonSerializable(typeof(string))]
internal partial class PermissionJsonContext : JsonSerializerContext;
