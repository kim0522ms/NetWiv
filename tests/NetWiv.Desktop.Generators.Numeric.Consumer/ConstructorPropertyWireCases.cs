using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

internal sealed class OptionalConstructorDto<T>
{
    public T Constructor { get; init; } = default!;
    public int Label { get; init; }
}
internal sealed class RequiredConstructorProperty { [JsonRequired] public int Constructor {get;set;} }
internal sealed class IgnoredConstructorInput { public int Constructor=>7; }
internal sealed class UnknownConstructorProperty
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Constructor {get;set;}
}
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(OptionalConstructorDto<int>), TypeInfoPropertyName="OptionalDto")]
[JsonSerializable(typeof(RequiredConstructorProperty))]
[JsonSerializable(typeof(IgnoredConstructorInput))]
[JsonSerializable(typeof(UnknownConstructorProperty))]
internal partial class ConstructorPropertyContext : JsonSerializerContext;
internal static class ConstructorPropertyCommands
{
    [DesktopEndpoint("constructor-optional")] internal static OptionalConstructorDto<int> Optional(OptionalConstructorDto<int> value)=>value;
    [DesktopEndpoint("constructor-required")] internal static RequiredConstructorProperty Required(RequiredConstructorProperty value)=>value;
    [DesktopEndpoint("constructor-ignored")] internal static IgnoredConstructorInput Ignored(IgnoredConstructorInput value)=>value;
    [DesktopEndpoint("constructor-unknown")] internal static UnknownConstructorProperty Unknown(UnknownConstructorProperty value)=>value;
}
internal static class ConstructorPropertyCases
{
    public static List<(string Endpoint,string Json,JsonElement? Expected)> Build()
    {
        var cases=new List<(string Endpoint,string Json,JsonElement? Expected)>();
        void Add<T>(string endpoint,string json,JsonTypeInfo<T> info)
        {
            JsonElement? expected;
            try { expected=JsonSerializer.SerializeToElement(JsonSerializer.Deserialize(json,info)!,info); }
            catch(JsonException) { expected=null; }
            cases.Add((endpoint,json,expected));
        }
        foreach(var json in new[]{"{\"constructor\":7}","{}","{\"constructor\":\"bad\"}"}) Add("constructor-required",json,ConstructorPropertyContext.Default.RequiredConstructorProperty);
        foreach(var json in new[]{"{}","{\"constructor\":\"ignored\"}"}) Add("constructor-ignored",json,ConstructorPropertyContext.Default.IgnoredConstructorInput);
        foreach(var json in new[]{"{}","{\"constructor\":7}"}) Add("constructor-unknown",json,ConstructorPropertyContext.Default.UnknownConstructorProperty);
        foreach(var json in new[]{"{}","{\"constructor\":9}","{\"constructor\":\"bad\"}","{\"label\":5}"}) Add("constructor-optional",json,ConstructorPropertyContext.Default.OptionalDto);
        return cases;
    }
}
