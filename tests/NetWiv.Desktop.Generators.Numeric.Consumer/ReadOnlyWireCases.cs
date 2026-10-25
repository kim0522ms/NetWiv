using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

internal sealed class ReadOnlyWire
{
    [JsonConstructor] public ReadOnlyWire(int ctorValue=3) { CtorValue=ctorValue; }
    public int CtorValue {get;}
    public int Scalar => 7;
    public string Text => "fixed";
    public int PrivateSetter {get;private set;} = 8;
    public int Mutable {get;set;}
    public int Init {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.Never)] public int Always => 12;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int Conditional => 14;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ConditionalText => "kept";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? NullText => null;
    public readonly int Field = 10;
    public readonly List<int> ListField = [6];
    [JsonIgnore(Condition=JsonIgnoreCondition.Never)] public readonly int AlwaysField = 13;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public readonly int ConditionalField = 15;
    public List<int> Items {get;} = [1,2];
    public int[] Array {get;} = [3];
    public Dictionary<string,int> Map {get;} = new() { ["key"] = 4 };
    public IReadOnlyList<int> ReadOnlyList {get;} = [5];
}
internal sealed class ReadOnlyBytes { public byte[] Bytes {get;} = [65,66]; }
internal sealed class ReadOnlyGuard { public int Throwing => throw new InvalidOperationException("Suppressed getter must not run."); }
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, IncludeFields=true, IgnoreReadOnlyProperties=false, IgnoreReadOnlyFields=false, GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ReadOnlyWire))]
internal partial class ReadOnly00Metadata : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, IncludeFields=true, IgnoreReadOnlyProperties=false, IgnoreReadOnlyFields=true, GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ReadOnlyWire))]
internal partial class ReadOnly01Metadata : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, IncludeFields=true, IgnoreReadOnlyProperties=true, IgnoreReadOnlyFields=false, GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ReadOnlyWire))]
internal partial class ReadOnly10Metadata : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, IncludeFields=true, IgnoreReadOnlyProperties=true, IgnoreReadOnlyFields=true, GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ReadOnlyWire))]
[JsonSerializable(typeof(ReadOnlyBytes))]
[JsonSerializable(typeof(ReadOnlyGuard))]
internal partial class ReadOnly11Metadata : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, IncludeFields=true, IgnoreReadOnlyProperties=false, IgnoreReadOnlyFields=false, GenerationMode=JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(ReadOnlyWire))]
internal partial class ReadOnly00Default : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,IncludeFields=true,IgnoreReadOnlyProperties=true,IgnoreReadOnlyFields=true,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ReadOnlyWire),GenerationMode=JsonSourceGenerationMode.Default)]
internal partial class ReadOnlyDefaultOverrideOracle : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,IncludeFields=true,IgnoreReadOnlyProperties=true,IgnoreReadOnlyFields=true,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ReadOnlyWire),GenerationMode=JsonSourceGenerationMode.Serialization)]
internal partial class ReadOnlySerializeOnlyOracle : JsonSerializerContext;
internal static class ReadOnlyCommands {
[DesktopEndpoint("readonly-00-metadata",JsonContext=typeof(ReadOnly00Metadata))] internal static ReadOnlyWire R00Metadata(ReadOnlyWire value)=>value;
[DesktopEndpoint("readonly-01-metadata",JsonContext=typeof(ReadOnly01Metadata))] internal static ReadOnlyWire R01Metadata(ReadOnlyWire value)=>value;
[DesktopEndpoint("readonly-10-metadata",JsonContext=typeof(ReadOnly10Metadata))] internal static ReadOnlyWire R10Metadata(ReadOnlyWire value)=>value;
[DesktopEndpoint("readonly-11-metadata",JsonContext=typeof(ReadOnly11Metadata))] internal static ReadOnlyWire R11Metadata(ReadOnlyWire value)=>value;
[DesktopEndpoint("readonly-00-default",JsonContext=typeof(ReadOnly00Default))] internal static ReadOnlyWire R00Default(ReadOnlyWire value)=>value;
[DesktopEndpoint("readonly-bytes",JsonContext=typeof(ReadOnly11Metadata))] internal static ReadOnlyBytes Bytes(ReadOnlyBytes value)=>value;
[DesktopEndpoint("readonly-guard",JsonContext=typeof(ReadOnly11Metadata))] internal static ReadOnlyGuard Guard(ReadOnlyGuard value)=>value;
}
internal static class ReadOnlyCases
{
    public const int Count=7;
    public const string Input="""{"ctorValue":4,"mutable":9,"init":11,"scalar":{"ignored":true},"privateSetter":"ignored"}""";
    public static List<(string Endpoint,string Json,JsonElement? Expected)> Build()
    {
        PresetCases.CheckOracles();
        TaggedNumberCases.CheckOracles();
        InheritedInitCases.CheckOracles();
        var cases=new List<(string Endpoint,string Json,JsonElement? Expected)>();
        void Add<T>(string endpoint,string json,JsonTypeInfo<T> info)
        {
            var parsed=JsonSerializer.Deserialize(json,info);
            cases.Add((endpoint,json,JsonSerializer.SerializeToElement<T>(parsed!,info)));
        }
        Add("readonly-00-metadata",Input,ReadOnly00Metadata.Default.ReadOnlyWire);
        Add("readonly-01-metadata",Input,ReadOnly01Metadata.Default.ReadOnlyWire);
        Add("readonly-10-metadata",Input,ReadOnly10Metadata.Default.ReadOnlyWire);
        Add("readonly-11-metadata",Input,ReadOnly11Metadata.Default.ReadOnlyWire);
        Add("readonly-00-default",Input,ReadOnly00Default.Default.ReadOnlyWire);
        Add("readonly-bytes","""{"bytes":"ignored"}""",ReadOnly11Metadata.Default.ReadOnlyBytes);
        Add("readonly-guard","{}",ReadOnly11Metadata.Default.ReadOnlyGuard);
        var inherit=JsonSerializer.Deserialize(Input,ReadOnlyDefaultOverrideOracle.Default.ReadOnlyWire)!;
        var defaultOverride=JsonSerializer.SerializeToElement(inherit,ReadOnlyDefaultOverrideOracle.Default.ReadOnlyWire);
        var metadata=cases.Single(item=>item.Endpoint=="readonly-11-metadata").Expected!.Value;
        if(defaultOverride.EnumerateObject().Count()==metadata.EnumerateObject().Count())
            throw new Exception("Review the readonly per-type Default diagnostic: the static oracle no longer demonstrates divergent fast-path members.");
        // Serialization-only per-type metadata is not a bidirectional endpoint contract.
        try { JsonSerializer.Deserialize(Input,ReadOnlySerializeOnlyOracle.Default.ReadOnlyWire); throw new Exception("Serialization-only metadata unexpectedly supports endpoint deserialization."); }
        catch(InvalidOperationException) { }
        if(cases.Count!=Count) throw new Exception("Readonly policy case count mismatch.");
        return cases;
    }
    public static void AssertEquivalent(JsonElement actual,JsonElement expected,string label)
    {
        if(actual.ValueKind!=expected.ValueKind) throw new Exception("Readonly kind differs: "+label);
        if(actual.ValueKind==JsonValueKind.Object)
        {
            if(actual.EnumerateObject().Count()!=expected.EnumerateObject().Count()) throw new Exception("Readonly member count differs: "+label);
            foreach(var property in expected.EnumerateObject()) AssertEquivalent(actual.GetProperty(property.Name),property.Value,label+"."+property.Name);
        }
        else if(actual.ValueKind==JsonValueKind.Array)
        {
            if(actual.GetArrayLength()!=expected.GetArrayLength()) throw new Exception("Readonly item count differs: "+label);
            for(var i=0;i<actual.GetArrayLength();i++) AssertEquivalent(actual[i],expected[i],label);
        }
        else if(actual.GetRawText()!=expected.GetRawText()) throw new Exception("Readonly value differs: "+label);
    }

}
