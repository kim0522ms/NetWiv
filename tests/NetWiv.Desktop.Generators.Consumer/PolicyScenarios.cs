using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

internal sealed class PolicyPayload
{
    public string? URLValue { get; set; } = "initial";
    public int Field = 9;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Zero { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public string? AlwaysNull { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)] public string? InputOnly { get; set; } = "seed-input";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)] public string? OutputOnly { get; set; } = "seed-output";
    public int Computed => Field + 1;
    public string SetterOnly { set => InputOnly = value; }
    [JsonExtensionData] public IDictionary<string, JsonElement>? Extra { get; set; }
}

internal class PlainInitBase
{
    public string Label { get; init; } = "plain-initial";
}

internal sealed class PlainInit : PlainInitBase
{
    public static int Constructions;
    public PlainInit() { Constructions++; }
}

internal sealed partial class GenericInit<T> where T : struct
{
    public static int Constructions;
    public GenericInit() { Constructions++; }
    public string Label { get; init; } = "generic-initial";
    public T Value { get; init; }
}

internal sealed class ReadonlyExtras
{
    [JsonInclude, JsonExtensionData] public readonly Dictionary<string, JsonElement> Extra = new(StringComparer.Ordinal);
}

internal sealed class SeededExtras
{
    [JsonExtensionData] public Dictionary<string, JsonElement> Extra { get; set; } = new(StringComparer.Ordinal) { ["preset"] = PolicyScenarios.Json("1") };
}

internal sealed record PolicyDefaults(long Id = 9, string? Note = "ctor-default");

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind"), JsonDerivedType(typeof(PolicyVariant), "variant")]
internal abstract class PolicyRoot;
internal sealed class PolicyVariant : PolicyRoot
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

internal sealed class IgnoredInput
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenReading)] public Action? Ignored { get; set; }
}
internal sealed class IgnoredOutput
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)] public Action? Ignored { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, IncludeFields = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PolicyPayload))]
[JsonSerializable(typeof(GenericInit<long>))]
[JsonSerializable(typeof(ReadonlyExtras))]
[JsonSerializable(typeof(PolicyDefaults))]
internal partial class CamelPolicy : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PolicyPayload))]
internal partial class SnakePolicy : JsonSerializerContext;

internal static class PolicyEndpoints
{
    public static int CamelCalls;
    [DesktopEndpoint("policy-camel", JsonContext = typeof(CamelPolicy))]
    internal static PolicyPayload Camel(PolicyPayload request) { CamelCalls++; return request; }
    [DesktopEndpoint("policy-snake", JsonContext = typeof(SnakePolicy))]
    internal static PolicyPayload Snake(PolicyPayload request) => request;
    [DesktopEndpoint("policy-generic", JsonContext = typeof(CamelPolicy))]
    internal static GenericInit<long> Generic(GenericInit<long> request) => request;
    [DesktopEndpoint("policy-plain", JsonContext = typeof(CamelPolicy))]
    internal static PlainInit Plain(PlainInit request) => request;
    [DesktopEndpoint("policy-readonly", JsonContext = typeof(CamelPolicy))]
    internal static ReadonlyExtras Readonly(ReadonlyExtras request) => request;
    [DesktopEndpoint("policy-defaults", JsonContext = typeof(CamelPolicy))]
    internal static PolicyDefaults Defaults(PolicyDefaults request) => request;
    [DesktopEndpoint("policy-output-collision", JsonContext = typeof(CamelPolicy))]
    internal static PolicyPayload Collision(bool request) => new() { Extra = new Dictionary<string, JsonElement> { ["urlValue"] = PolicyScenarios.Json("1") } };
    [DesktopEndpoint("policy-tag-collision", JsonContext = typeof(CamelPolicy))]
    internal static PolicyRoot TagCollision(bool request) => new PolicyVariant { Extra = new() { ["kind"] = PolicyScenarios.Json("\"other\"") } };
    [DesktopEndpoint("policy-undefined", JsonContext = typeof(CamelPolicy))]
    internal static PolicyPayload Undefined(bool request) => new() { Extra = new Dictionary<string, JsonElement> { ["undefined"] = default } };
    [DesktopEndpoint("policy-seeded", JsonContext = typeof(CamelPolicy))]
    internal static SeededExtras Seeded(SeededExtras request) => request;
    [DesktopEndpoint("policy-input-only", JsonContext = typeof(CamelPolicy))]
    internal static bool InputOnly(IgnoredInput request) => request.Ignored is null;
    [DesktopEndpoint("policy-output-only", JsonContext = typeof(CamelPolicy))]
    internal static IgnoredOutput OutputOnly(bool request) => new();
    [DesktopEndpoint("policy-depth-output", JsonContext = typeof(CamelPolicy))]
    internal static PolicyPayload DepthOutput(bool request) => new() { Extra = new Dictionary<string, JsonElement> { ["deep"] = PolicyScenarios.Deep() } };
}

internal static class PolicyScenarios
{
    public const int Results = 17;
    public const string Values = """{"field":7,"inputOnly":"provided","outputOnly":42,"computed":{},"setterOnly":"setter","x":{"nested":[true,1]},"__proto__":"safe"}""";
    private const string SnakeValues = """{"field":3,"url_value":null,"extraThing":true}""";
    public static void Permit(EndpointPermissions permissions)
    {
        foreach (var id in new[] { "policy-camel", "policy-snake", "policy-generic", "policy-plain", "policy-readonly", "policy-defaults", "policy-output-collision", "policy-tag-collision",
            "policy-undefined", "policy-seeded", "policy-input-only", "policy-output-only", "policy-depth-output" }) permissions.AllowLocal(id);
    }
    public static void Enqueue(Action<string, string, string> send)
    {
        send("policy-empty", "policy-camel", "{}");
        send("policy-values", "policy-camel", Values);
        send("policy-snake", "policy-snake", SnakeValues);
        send("policy-generic-empty", "policy-generic", "{}");
        send("policy-generic-present", "policy-generic", """{"label":"set","value":"7"}""");
        send("policy-plain-empty", "policy-plain", "{}");
        send("policy-plain-present", "policy-plain", """{"label":"plain-set"}""");
        send("policy-readonly", "policy-readonly", """{"__proto__":[1,true],"case":null}""");
        send("policy-defaults", "policy-defaults", "{}");
        send("policy-output-collision", "policy-output-collision", "true");
        send("policy-tag-collision", "policy-tag-collision", "true");
        send("policy-undefined", "policy-undefined", "true");
        send("policy-seeded", "policy-seeded", """{"preset":2}""");
        send("policy-duplicate", "policy-camel", """{"x":1,"x":2}""");
        send("policy-input-only", "policy-input-only", """{"ignored":{"not":"a delegate"}}""");
        send("policy-output-only", "policy-output-only", "true");
        send("policy-depth-output", "policy-depth-output", "true");
        // Native ingress must reject a deeply nested extension subtree before invoking user code.
        send("policy-depth-input", "policy-camel", "{\"deep\":" + new string('[', 70) + "0" + new string(']', 70) + "}");
    }

    public static void Verify(Func<string, JsonElement> value, Func<string, bool> failed)
    {
        Compare(value("policy-empty"), Oracle("{}", CamelPolicy.Default.PolicyPayload));
        Compare(value("policy-values"), Oracle(Values, CamelPolicy.Default.PolicyPayload));
        Compare(value("policy-snake"), Oracle(SnakeValues, SnakePolicy.Default.PolicyPayload));
        var empty = value("policy-generic-empty");
        Check(empty.GetProperty("label").GetString() == "generic-initial" && empty.GetProperty("value").GetString() == "0", "Closed generic init defaults must survive absent input.");
        var set = value("policy-generic-present");
        Check(set.GetProperty("label").GetString() == "set" && set.GetProperty("value").GetString() == "7", "Closed generic public init accessors must accept present input.");
        Check(value("policy-plain-empty").GetProperty("label").GetString() == "plain-initial" && value("policy-plain-present").GetProperty("label").GetString() == "plain-set", "Non-generic init defaults and present assignment use static net8 accessors.");
        Check(PlainInit.Constructions == 2 && GenericInit<long>.Constructions == 2, "Each DTO constructor executes exactly once per accepted request.");
        Check(value("policy-readonly").GetProperty("__proto__")[1].GetBoolean() && value("policy-readonly").GetProperty("case").ValueKind == JsonValueKind.Null,
            "Readonly included extension fields retain cloned JSON values after the input document is disposed.");
        Check(value("policy-defaults").GetProperty("id").GetString() == "9" && value("policy-defaults").GetProperty("note").GetString() == "ctor-default", "Declared constructor defaults are preserved.");
        Check(value("policy-input-only").GetBoolean() && value("policy-output-only").GetRawText() == "{}", "Unused direction types need no fabricated delegate mapping.");
        foreach (var id in new[] { "policy-output-collision", "policy-tag-collision", "policy-undefined", "policy-seeded", "policy-duplicate", "policy-depth-output" })
            Check(failed(id), "Invalid extension output/input must fail: " + id);
        Check(PolicyEndpoints.CamelCalls == 2, "Duplicate keys and overdeep extension input must not enter the handler.");
    }

    public static JsonElement Json(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
    public static JsonElement Deep() { using var document = JsonDocument.Parse(new string('[', 70) + "0" + new string(']', 70), new JsonDocumentOptions { MaxDepth = 128 }); return document.RootElement.Clone(); }
    private static JsonElement Oracle(string json, JsonTypeInfo<PolicyPayload> metadata) => JsonSerializer.SerializeToElement(JsonSerializer.Deserialize(json, metadata)!, metadata);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Compare(JsonElement actual, JsonElement expected)
    {
        if (actual.ValueKind != expected.ValueKind) throw new Exception("JSON policy kind mismatch.");
        if (actual.ValueKind == JsonValueKind.Object)
        {
            Check(actual.EnumerateObject().Count() == expected.EnumerateObject().Count(), "JSON policy property count differs: actual=" + actual.GetRawText() + ", oracle=" + expected.GetRawText());
            foreach (var property in expected.EnumerateObject()) { Check(actual.TryGetProperty(property.Name, out var item), "Missing policy property: " + property.Name); Compare(item, property.Value); }
        }
        else if (actual.ValueKind == JsonValueKind.Array)
        {
            Check(actual.GetArrayLength() == expected.GetArrayLength(), "JSON policy array length mismatch.");
            for (var index = 0; index < actual.GetArrayLength(); index++) Compare(actual[index], expected[index]);
        }
        else Check(actual.GetRawText() == expected.GetRawText(), "JSON policy scalar mismatch.");
    }
}
