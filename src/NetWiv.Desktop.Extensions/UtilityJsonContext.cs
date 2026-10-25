using System.Text.Json.Serialization;

namespace NetWiv.Desktop.Extensions;

[JsonSerializable(typeof(Dictionary<string, WindowPlacement>))]
[JsonSerializable(typeof(PersistedFileGrant[]))]
internal partial class UtilityJsonContext : JsonSerializerContext;
