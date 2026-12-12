using System.Text.Json.Serialization;
using NetWiv.Desktop;

internal class BaseFieldPayload
{
    public virtual string Name { get; set; } = "";
    [JsonInclude] public long BaseField = 0;
    [JsonIgnore] public Action? Ignored = null;
}

internal sealed class FieldPayload : BaseFieldPayload
{
    public FieldPayload(IReadOnlyDictionary<string, long?> values) => Values = values;
    [JsonPropertyName("title")] public override string Name { get; set; } = "";
    [JsonInclude, JsonPropertyName("wire-map")] public readonly IReadOnlyDictionary<string, long?> Values;
    [JsonInclude] public required int Count;
    public int NotIncluded = 123;
}

internal record BaseRecordPayload(long Revision);
internal sealed record DerivedRecordPayload(int Count, long Revision) : BaseRecordPayload(Revision);

internal static class FieldEndpoints
{
    [DesktopEndpoint("field-dto")]
    internal static FieldPayload Echo(FieldPayload request) => request;

    [DesktopEndpoint("record-dto")]
    internal static DerivedRecordPayload EchoRecord(DerivedRecordPayload request) => request;

    [DesktopEndpoint("dictionary")]
    internal static IReadOnlyDictionary<string, List<long?>> Dictionary(IDictionary<string, List<long?>> request) =>
        new Dictionary<string, List<long?>>(request, StringComparer.Ordinal);
}
