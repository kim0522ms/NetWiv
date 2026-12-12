using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

internal sealed class PresetProbe
{
    [JsonConstructor] public PresetProbe(int count, string text) { Count=count; Text=text; }
    public int Count {get;}
    public string Text {get;}
    public int Mutable {get;set;}
    public string? Optional {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.Never)] public int Always {get;set;}
    [JsonIgnore] public Action? Ignored {get;set;}
}
internal enum PresetState { First=1, Second=2 }
[JsonConverter(typeof(JsonStringEnumConverter<PresetNamed>))] internal enum PresetNamed { Named=1 }
internal sealed class PresetValues
{
    public long Exact {get;set;}
    public decimal Price {get;set;}
    public DateOnly Date {get;set;}
    public TimeOnly Clock {get;set;}
    public TimeSpan Duration {get;set;}
    public Uri? Link {get;set;}
    public char Letter {get;set;}
    public PresetState State {get;set;}
    public PresetNamed Named {get;set;}
    public string[] Names {get;set;} = [];
    public byte[] Data {get;set;} = [];
}
internal sealed class PresetRequired
{
    [JsonConstructor] public PresetRequired(int? id,string? name,int optional=8) { Id=id; Name=name; Optional=optional; }
    public int? Id {get;}
    public string? Name {get;}
    public int Optional {get;}
    public required string RequiredText {get;set;}
    [JsonRequired] public int Code {get;set;}
}
internal sealed class PresetSeededRequired
{
    [System.Diagnostics.CodeAnalysis.SetsRequiredMembers] public PresetSeededRequired() { Value="seed"; }
    public required string Value {get;init;}
}
internal sealed class PresetConstructorChoice
{
    public PresetConstructorChoice() { State=1; }
    public PresetConstructorChoice(int state) { State=state; }
    public int State {get;}
}
internal sealed class PresetContainers
{
    public List<PresetProbe> Items {get;set;}=[];
    public IReadOnlyDictionary<string,PresetProbe> Map {get;set;}=new Dictionary<string,PresetProbe>();
}
internal sealed class PresetBox<T> { public T Value {get;set;}=default!; }
internal sealed class PresetNonNullBox<T> where T : notnull { public T Value {get;set;}=default!; }
internal sealed class PresetExtensionCollision
{
    public int Count {get;set;}=1;
    [JsonExtensionData] public Dictionary<string,JsonElement> Extra {get;set;}=new();
}
#nullable disable
internal sealed class PresetOblivious { public string Text {get;set;} }
#nullable restore
[JsonSourceGenerationOptions(JsonSerializerDefaults.General,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PresetProbe))]
[JsonSerializable(typeof(PresetValues))]
[JsonSerializable(typeof(PresetRequired))]
[JsonSerializable(typeof(PresetSeededRequired))]
[JsonSerializable(typeof(PresetConstructorChoice))]
[JsonSerializable(typeof(PresetContainers))]
[JsonSerializable(typeof(PresetExtensionCollision))]
internal partial class PresetGeneralOracle : JsonSerializerContext;
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PresetProbe))]
[JsonSerializable(typeof(PresetValues))]
internal partial class PresetWebOracle : JsonSerializerContext;
[JsonSourceGenerationOptions(JsonSerializerDefaults.General,GenerationMode=JsonSourceGenerationMode.Metadata,PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive=true,NumberHandling=JsonNumberHandling.AllowReadingFromString|JsonNumberHandling.WriteAsString,UseStringEnumConverter=true,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PresetProbe))]
[JsonSerializable(typeof(PresetValues))]
internal partial class PresetGeneralOverride : JsonSerializerContext;
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,GenerationMode=JsonSourceGenerationMode.Metadata,PropertyNamingPolicy=JsonKnownNamingPolicy.Unspecified,
    PropertyNameCaseInsensitive=false,NumberHandling=JsonNumberHandling.Strict,UseStringEnumConverter=false)]
[JsonSerializable(typeof(PresetProbe))]
internal partial class PresetWebOverride : JsonSerializerContext;
internal static class PresetCommands
{
    [DesktopEndpoint("preset-general",JsonContext=typeof(PresetGeneralOracle))] internal static PresetProbe General(PresetProbe value)=>value;
    [DesktopEndpoint("preset-general-values",JsonContext=typeof(PresetGeneralOracle))] internal static PresetValues GeneralValues(PresetValues value)=>value;
    [DesktopEndpoint("preset-web",JsonContext=typeof(PresetWebOracle))] internal static PresetProbe Web(PresetProbe value)=>value;
    [DesktopEndpoint("preset-web-values",JsonContext=typeof(PresetWebOracle))] internal static PresetValues WebValues(PresetValues value)=>value;
    [DesktopEndpoint("preset-general-override",JsonContext=typeof(PresetGeneralOverride))] internal static PresetProbe GeneralOverride(PresetProbe value)=>value;
    [DesktopEndpoint("preset-general-override-values",JsonContext=typeof(PresetGeneralOverride))] internal static PresetValues GeneralOverrideValues(PresetValues value)=>value;
    [DesktopEndpoint("preset-web-override",JsonContext=typeof(PresetWebOverride))] internal static PresetProbe WebOverride(PresetProbe value)=>value;
    [DesktopEndpoint("preset-general-required",JsonContext=typeof(PresetGeneralOracle))] internal static PresetRequired Required(PresetRequired value)=>value;
    [DesktopEndpoint("preset-general-seeded",JsonContext=typeof(PresetGeneralOracle))] internal static PresetSeededRequired Seeded(PresetSeededRequired value)=>value;
    [DesktopEndpoint("preset-general-constructor",JsonContext=typeof(PresetGeneralOracle))] internal static PresetConstructorChoice Constructor(PresetConstructorChoice value)=>value;
    [DesktopEndpoint("preset-general-containers",JsonContext=typeof(PresetGeneralOracle))] internal static PresetContainers Containers(PresetContainers value)=>value;
}
#if NETWIV_JSON10
[JsonSourceGenerationOptions(JsonSerializerDefaults.Strict,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PresetProbe))]
[JsonSerializable(typeof(PresetValues))]
[JsonSerializable(typeof(PresetRequired))]
[JsonSerializable(typeof(PresetSeededRequired))]
[JsonSerializable(typeof(PresetConstructorChoice))]
[JsonSerializable(typeof(PresetContainers))]
[JsonSerializable(typeof(PresetConstructorDirection))]
[JsonSerializable(typeof(PresetOblivious))]
[JsonSerializable(typeof(PresetBox<string>))]
[JsonSerializable(typeof(PresetNonNullBox<string>))]
[JsonSerializable(typeof(PresetRequiredConstructorDirection))]
internal partial class PresetStrictOracle : JsonSerializerContext;
internal sealed class PresetConstructorDirection
{
    [JsonConstructor] public PresetConstructorDirection(int output=9) { Output=output; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenReading)] public int Output {get;}
}
internal sealed class PresetRequiredConstructorDirection
{
    [JsonConstructor] public PresetRequiredConstructorDirection(int output) { Output=output; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenReading)] public int Output {get;}
}
[JsonSourceGenerationOptions(JsonSerializerDefaults.Strict,GenerationMode=JsonSourceGenerationMode.Metadata,PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive=true,RespectNullableAnnotations=false,RespectRequiredConstructorParameters=false,AllowDuplicateProperties=true,UnmappedMemberHandling=JsonUnmappedMemberHandling.Skip,
    NumberHandling=JsonNumberHandling.AllowReadingFromString|JsonNumberHandling.WriteAsString,UseStringEnumConverter=true)]
[JsonSerializable(typeof(PresetProbe))]
internal partial class PresetStrictOverride : JsonSerializerContext;
internal static class StrictPresetCommands
{
    [DesktopEndpoint("preset-strict",JsonContext=typeof(PresetStrictOracle))] internal static PresetProbe Strict(PresetProbe value)=>value;
    [DesktopEndpoint("preset-strict-values",JsonContext=typeof(PresetStrictOracle))] internal static PresetValues Values(PresetValues value)=>value;
    [DesktopEndpoint("preset-strict-override",JsonContext=typeof(PresetStrictOverride))] internal static PresetProbe Override(PresetProbe value)=>value;
    [DesktopEndpoint("preset-strict-required",JsonContext=typeof(PresetStrictOracle))] internal static PresetRequired Required(PresetRequired value)=>value;
    [DesktopEndpoint("preset-strict-seeded",JsonContext=typeof(PresetStrictOracle))] internal static PresetSeededRequired Seeded(PresetSeededRequired value)=>value;
    [DesktopEndpoint("preset-strict-constructor",JsonContext=typeof(PresetStrictOracle))] internal static PresetConstructorChoice Constructor(PresetConstructorChoice value)=>value;
    [DesktopEndpoint("preset-strict-containers",JsonContext=typeof(PresetStrictOracle))] internal static PresetContainers Containers(PresetContainers value)=>value;
    [DesktopEndpoint("preset-strict-constructor-direction",JsonContext=typeof(PresetStrictOracle))] internal static PresetConstructorDirection Direction(PresetConstructorDirection value)=>value;
    [DesktopEndpoint("preset-strict-oblivious",JsonContext=typeof(PresetStrictOracle))] internal static PresetOblivious Oblivious(PresetOblivious value)=>value;
    [DesktopEndpoint("preset-strict-generic",JsonContext=typeof(PresetStrictOracle))] internal static PresetBox<string> Generic(PresetBox<string> value)=>value;
    [DesktopEndpoint("preset-strict-generic-notnull",JsonContext=typeof(PresetStrictOracle))] internal static PresetNonNullBox<string> NotNull(PresetNonNullBox<string> value)=>value;
    [DesktopEndpoint("preset-strict-required-constructor-direction",JsonContext=typeof(PresetStrictOracle))] internal static PresetRequiredConstructorDirection RequiredDirection(PresetRequiredConstructorDirection value)=>value;
}
[JsonSourceGenerationOptions(DefaultIgnoreCondition=JsonIgnoreCondition.WhenWriting,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PresetProbe))]
[JsonSerializable(typeof(DefaultDirectionProbe))]
internal partial class DefaultWritingOracle : JsonSerializerContext;
[JsonSourceGenerationOptions(DefaultIgnoreCondition=JsonIgnoreCondition.WhenReading,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(PresetProbe))]
[JsonSerializable(typeof(DefaultDirectionProbe))]
internal partial class DefaultReadingOracle : JsonSerializerContext;
internal sealed class DefaultDirectionProbe
{
    public int Count {get;set;}
    public string? Text {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWriting)] public int Input {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenReading)] public int Output {get;set;} = 7;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int Conditional {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.Never)] public int Always {get;set;}
    [JsonExtensionData] public Dictionary<string,JsonElement> Extra {get;set;} = new();
}
internal static class DefaultDirectionCommands
{
    [DesktopEndpoint("default-writing",JsonContext=typeof(DefaultWritingOracle))] internal static DefaultDirectionProbe Writing(DefaultDirectionProbe value)=>value;
    [DesktopEndpoint("default-reading",JsonContext=typeof(DefaultReadingOracle))] internal static DefaultDirectionProbe Reading(DefaultDirectionProbe value)=>value;
}
#endif
internal static class PresetCases
{
    public static void CheckOracles()
    {
        var general=PresetGeneralOracle.Default;
        var web=PresetWebOracle.Default;
        if(general.Options.PropertyNameCaseInsensitive || general.Options.NumberHandling!=JsonNumberHandling.Strict ||
            !web.Options.PropertyNameCaseInsensitive || web.Options.NumberHandling!=JsonNumberHandling.AllowReadingFromString)
            throw new Exception("Named preset static options differ.");
        var absent=JsonSerializer.Deserialize("{}",general.PresetProbe)!;
        if(absent.Count!=0 || absent.Text is not null) throw new Exception("General constructor defaults changed.");
        var repeated=JsonSerializer.Deserialize("{\"Count\":1,\"Count\":2,\"Unknown\":true}",general.PresetProbe)!;
        if(repeated.Count!=2) throw new Exception("General repeated member behavior changed.");
        using(var text=JsonDocument.Parse("\"overwritten\""))
        {
            var collision=new PresetExtensionCollision();
            collision.Extra.Add("Count",text.RootElement.Clone());
            var output=JsonSerializer.SerializeToElement(collision,general.PresetExtensionCollision);
            if(output.EnumerateObject().Count(property=>property.Name=="Count")!=2 || output.GetProperty("Count").GetString()!="overwritten")
                throw new Exception("Preset extension collision no longer demonstrates the typed-output hazard; review the diagnostic.");
        }
        var caseFold=JsonSerializer.Deserialize("{\"COUNT\":\"3\",\"tExT\":null,\"MUTABLE\":\"4\"}",web.PresetProbe)!;
        if(caseFold.Count!=3 || caseFold.Mutable!=4 || caseFold.Text is not null) throw new Exception("Web implicit read policy differs.");
#if NETWIV_JSON10
        var strict=PresetStrictOracle.Default;
        if(!strict.Options.RespectNullableAnnotations || !strict.Options.RespectRequiredConstructorParameters ||
            strict.Options.AllowDuplicateProperties || strict.Options.UnmappedMemberHandling!=JsonUnmappedMemberHandling.Disallow)
            throw new Exception("Strict preset static options differ.");
        foreach(var json in new[]{"{}","{\"Count\":1,\"Text\":null}","{\"Count\":1,\"Text\":\"x\",\"Unknown\":true}","{\"Count\":1,\"Text\":\"x\",\"Count\":2}"})
        {
            try { JsonSerializer.Deserialize(json,strict.PresetProbe); throw new Exception("Strict oracle accepted invalid input: "+json); }
            catch(JsonException) { }
        }
        const string directions="{\"Count\":1,\"Text\":\"x\",\"Mutable\":2,\"Optional\":null,\"Always\":3}";
        foreach(var info in new[]{DefaultWritingOracle.Default.PresetProbe,DefaultReadingOracle.Default.PresetProbe})
        {
            var parsed=JsonSerializer.Deserialize(directions,info)!;
            var result=JsonSerializer.SerializeToElement(parsed,info);
            if(parsed.Mutable!=2 || result.GetProperty("Count").GetInt32()!=1 || result.GetProperty("Optional").ValueKind!=JsonValueKind.Null || result.GetProperty("Always").GetInt32()!=3)
                throw new Exception("Metadata-wide directional defaults are no longer inert; review the mapping.");
        }
#endif
    }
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
        foreach(var json in new[]{"{}","null","{\"Count\":1,\"Text\":null,\"Count\":2,\"Unknown\":true}","{\"count\":3}","{\"Count\":\"4\"}"})
            Add("preset-general",json,PresetGeneralOracle.Default.PresetProbe);
        foreach(var json in new[]{"{}","null","{\"COUNT\":\"3\",\"tExT\":null,\"count\":\"4\",\"unknown\":true}","{\"Count\":{},\"Text\":\"x\"}"})
            Add("preset-web",json,PresetWebOracle.Default.PresetProbe);
        foreach(var json in new[]{"{\"COUNT\":\"5\",\"Text\":\"value\"}","{\"unknown\":true}"})
            Add("preset-general-override",json,PresetGeneralOverride.Default.PresetProbe);
        foreach(var json in new[]{"{\"count\":\"9\"}","{\"Count\":\"9\"}","{\"Count\":9,\"Text\":null}"})
            Add("preset-web-override",json,PresetWebOverride.Default.PresetProbe);
        const string values="{\"Exact\":9223372036854775807,\"Price\":123.456,\"Date\":\"2024-02-29\",\"Clock\":\"12:34:56.1234567\",\"Duration\":\"-1.02:03:04.0000005\",\"Link\":\"../opaque%20uri\",\"Letter\":\"x\",\"State\":99,\"Named\":\"Named\",\"Names\":[null,\"value\"],\"Data\":\"QUI=\"}";
        Add("preset-general-values",values,PresetGeneralOracle.Default.PresetValues);
        Add("preset-web-values",values.Replace("9223372036854775807","\"9223372036854775807\"",StringComparison.Ordinal),PresetWebOracle.Default.PresetValues);
        Add("preset-general-override-values",values.Replace("99","\"Second\"",StringComparison.Ordinal),PresetGeneralOverride.Default.PresetValues);
        foreach(var json in new[]{"{\"RequiredText\":\"x\",\"Code\":1}","{\"RequiredText\":null,\"Code\":1}","{}"})
            Add("preset-general-required",json,PresetGeneralOracle.Default.PresetRequired);
        Add("preset-general-seeded","{}",PresetGeneralOracle.Default.PresetSeededRequired);
        Add("preset-general-constructor","{\"State\":\"ignored\"}",PresetGeneralOracle.Default.PresetConstructorChoice);
        const string containers="{\"Items\":[null,{\"Count\":1,\"Text\":\"x\"}],\"Map\":{\"nullable\":null}}";
        Add("preset-general-containers",containers,PresetGeneralOracle.Default.PresetContainers);
#if NETWIV_JSON10
        foreach(var json in new[]{"{\"Count\":1,\"Text\":\"x\"}","null","{}","{\"Count\":1,\"Text\":null}","{\"Count\":1,\"Text\":\"x\",\"Unknown\":true}","{\"Count\":1,\"Text\":\"x\",\"Count\":2}"})
            Add("preset-strict",json,PresetStrictOracle.Default.PresetProbe);
        Add("preset-strict","{\"Count\":1,\"Text\":\"x\",\"Ignored\":{\"arbitrary\":true}}",PresetStrictOracle.Default.PresetProbe);
        Add("preset-strict-values",values,PresetStrictOracle.Default.PresetValues);
        Add("preset-strict-values",values.Replace("\"Data\":\"QUI=\"","\"Data\":null",StringComparison.Ordinal),PresetStrictOracle.Default.PresetValues);
        foreach(var json in new[]{"{}","{\"COUNT\":\"3\",\"count\":\"4\",\"tExT\":null,\"unknown\":true}"})
            Add("preset-strict-override",json,PresetStrictOverride.Default.PresetProbe);
        foreach(var json in new[]{"{\"Id\":null,\"Name\":null,\"RequiredText\":\"x\",\"Code\":1}","{\"RequiredText\":\"x\",\"Code\":1}","{\"Id\":null,\"Name\":null,\"RequiredText\":null,\"Code\":1}"})
            Add("preset-strict-required",json,PresetStrictOracle.Default.PresetRequired);
        Add("preset-strict-seeded","{}",PresetStrictOracle.Default.PresetSeededRequired);
        Add("preset-strict-constructor","{\"State\":\"ignored\"}",PresetStrictOracle.Default.PresetConstructorChoice);
        Add("preset-strict-containers",containers,PresetStrictOracle.Default.PresetContainers);
        Add("preset-strict-constructor-direction","{\"Output\":\"ignored\"}",PresetStrictOracle.Default.PresetConstructorDirection);
        Add("preset-strict-constructor-direction","{\"Output\":42}",PresetStrictOracle.Default.PresetConstructorDirection);
        Add("preset-strict-constructor-direction","{}",PresetStrictOracle.Default.PresetConstructorDirection);
        Add("preset-strict-oblivious","{\"Text\":null}",PresetStrictOracle.Default.PresetOblivious);
        Add("preset-strict-generic","{\"Value\":null}",PresetStrictOracle.Default.PresetBoxString);
        Add("preset-strict-generic-notnull","{\"Value\":null}",PresetStrictOracle.Default.PresetNonNullBoxString);
        Add("preset-strict-required-constructor-direction","{}",PresetStrictOracle.Default.PresetRequiredConstructorDirection);
        Add("preset-strict-required-constructor-direction","{\"Output\":42}",PresetStrictOracle.Default.PresetRequiredConstructorDirection);
        foreach(var json in new[]{"{}","{\"Count\":2,\"Text\":null,\"Input\":3,\"Output\":\"ignored\",\"extra\":{\"nested\":true}}","{\"Text\":\"kept\",\"Conditional\":5,\"Always\":0}"})
        {
            Add("default-writing",json,DefaultWritingOracle.Default.DefaultDirectionProbe);
            Add("default-reading",json,DefaultReadingOracle.Default.DefaultDirectionProbe);
        }
#endif
        return cases;
    }
}
