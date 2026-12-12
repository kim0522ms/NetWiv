using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

internal enum ModernWireName { [JsonStringEnumMemberName("wire-first")] First=1, Last=2 }
[JsonSourceGenerationOptions(UseStringEnumConverter=true)]
[JsonSerializable(typeof(ModernWireName))]
internal partial class ModernEnums : JsonSerializerContext;
internal static class ModernCommands
{
    [DesktopEndpoint("modern-enum",JsonContext=typeof(ModernEnums))] internal static ModernWireName Enum(ModernWireName value)=>value;
}
internal static class ModernWireScenarios
{
    public const int Results=3;
    private static readonly List<(string Id,string Endpoint,string Json,JsonElement? Expected)> cases=[];
    public static void Permit(EndpointPermissions permissions) { foreach(var id in new[]{"modern-enum"}) permissions.AllowLocal(id); }
    public static void Enqueue(Action<string,string,string> send)
    {
        Add("renamed","modern-enum","\"wire-first\"",ModernEnums.Default.ModernWireName);
        Add("renamed-case","modern-enum","\"WIRE-FIRST\"",ModernEnums.Default.ModernWireName);
        Add("renamed-number","modern-enum","99",ModernEnums.Default.ModernWireName);
        foreach(var item in cases) send(item.Id,item.Endpoint,item.Json);
    }
    private static void Add<T>(string id,string endpoint,string json,JsonTypeInfo<T> info)
    {
        JsonElement? expected;
        try { expected=JsonSerializer.SerializeToElement<T>(JsonSerializer.Deserialize(json,info)!,info); }
        catch(JsonException) { expected=null; }
        cases.Add((id,endpoint,json,expected));
    }
    public static void Verify(Func<string,JsonElement> value,Func<string,bool> failed)
    {
        foreach(var item in cases)
            if(item.Expected is { } expected) { if(value(item.Id).GetRawText()!=expected.GetRawText()) throw new Exception("Modern static oracle mismatch: "+item.Id); }
            else if(!failed(item.Id)) throw new Exception("Modern static oracle rejection missing: "+item.Id);
    }
}
