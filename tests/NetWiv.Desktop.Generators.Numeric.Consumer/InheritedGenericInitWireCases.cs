using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

internal class InheritedInitBase<T>
{
    public static int Constructions;
    public InheritedInitBase() : this(default!) {}
    public InheritedInitBase(T seed) { Constructions++; Value=seed; }
    public T Value {get;init;}
    public string? Label {get;init;}="base-initial";
    public string? Optional {get;init;}="optional-initial";
}
internal sealed partial class InheritedInitDerived : InheritedInitBase<int>
{
    public static int DerivedConstructions;
    [JsonConstructor] public InheritedInitDerived(int ctor=3) : base(11) { DerivedConstructions++; Ctor=ctor; }
    public int Ctor {get;}
    public int Own {get;init;}=7;
}
internal sealed partial class InheritedInitImplicit : InheritedInitBase<int> { public int Own {get;init;}=17; }
internal record InheritedRecordBase<T>
{
    public static int Constructions;
    public InheritedRecordBase() { Constructions++; }
    public T Value {get;init;}=default!;
    public string? Label {get;init;}="record-initial";
}
internal sealed partial record InheritedInitRecord : InheritedRecordBase<int> { public int Own {get;init;}=19; }
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,NumberHandling=JsonNumberHandling.Strict,GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(InheritedInitDerived))]
[JsonSerializable(typeof(InheritedInitImplicit))]
[JsonSerializable(typeof(InheritedInitRecord))]
internal partial class InheritedInitContext : JsonSerializerContext;
internal static class InheritedInitCommands
{
    [DesktopEndpoint("inherited-generic-init",JsonContext=typeof(InheritedInitContext))] internal static InheritedInitDerived Explicit(InheritedInitDerived value)=>value;
    [DesktopEndpoint("inherited-generic-init-implicit",JsonContext=typeof(InheritedInitContext))] internal static InheritedInitImplicit Implicit(InheritedInitImplicit value)=>value;
    [DesktopEndpoint("inherited-generic-init-record",JsonContext=typeof(InheritedInitContext))] internal static InheritedInitRecord Record(InheritedInitRecord value)=>value;
}
internal static class InheritedInitCases
{
    public static void CheckOracles()
    {
        ResetCounts();
        var empty=JsonSerializer.Deserialize("{}",InheritedInitContext.Default.InheritedInitDerived)!;
        if(InheritedInitBase<int>.Constructions!=1 || InheritedInitDerived.DerivedConstructions!=1 || empty.Ctor!=3)
            throw new Exception("Inherited init source-metadata constructor must execute exactly once.");
        var full=JsonSerializer.Deserialize("{\"ctor\":4,\"value\":5,\"label\":\"set\",\"optional\":null,\"own\":9}",InheritedInitContext.Default.InheritedInitDerived)!;
        if(full.Ctor!=4 || full.Value!=5 || full.Label!="set" || full.Optional is not null || full.Own!=9)
            throw new Exception("Inherited init source-metadata present values differ.");
        if(InheritedInitBase<int>.Constructions!=2 || InheritedInitDerived.DerivedConstructions!=2)
            throw new Exception("Inherited init source-metadata constructor count differs.");
        // Metadata may assign default(T) to absent init members. The independent
        // codec deliberately preserves the original constructor/initializer state.
        if(typeof(JsonSerializer).Assembly.GetName().Version?.Major==8 && (empty.Value!=0 || empty.Label is not null || empty.Own!=0))
            throw new Exception("Review the framework8 absent-init boundary: metadata now preserves more initializers.");
        ResetCounts();
    }
    public static List<(string Endpoint,string Json,JsonElement? Expected)> Build()
    {
        var cases=new List<(string Endpoint,string Json,JsonElement? Expected)>();
        void Add<T>(string endpoint,string json,T expected,JsonTypeInfo<T> info)=>cases.Add((endpoint,json,JsonSerializer.SerializeToElement(expected,info)));
        Add("inherited-generic-init","{}",new InheritedInitDerived(),InheritedInitContext.Default.InheritedInitDerived);
        Add("inherited-generic-init","{\"value\":5}",new InheritedInitDerived {Value=5},InheritedInitContext.Default.InheritedInitDerived);
        Add("inherited-generic-init","{\"optional\":null}",new InheritedInitDerived {Optional=null},InheritedInitContext.Default.InheritedInitDerived);
        Add("inherited-generic-init","{\"ctor\":4,\"value\":5,\"label\":\"set\",\"optional\":null,\"own\":9}",new InheritedInitDerived(4) {Value=5,Label="set",Optional=null,Own=9},InheritedInitContext.Default.InheritedInitDerived);
        Add("inherited-generic-init-implicit","{}",new InheritedInitImplicit(),InheritedInitContext.Default.InheritedInitImplicit);
        Add("inherited-generic-init-implicit","{\"value\":6,\"label\":\"implicit\",\"optional\":null,\"own\":8}",new InheritedInitImplicit {Value=6,Label="implicit",Optional=null,Own=8},InheritedInitContext.Default.InheritedInitImplicit);
        Add("inherited-generic-init-record","{}",new InheritedInitRecord(),InheritedInitContext.Default.InheritedInitRecord);
        Add("inherited-generic-init-record","{\"value\":6,\"label\":\"record\",\"own\":8}",new InheritedInitRecord {Value=6,Label="record",Own=8},InheritedInitContext.Default.InheritedInitRecord);
        foreach(var json in new[]{"{\"value\":\"bad\"}","{\"ctor\":\"bad\"}"})
        {
            try { JsonSerializer.Deserialize(json,InheritedInitContext.Default.InheritedInitDerived); throw new Exception("Malformed init oracle unexpectedly accepted input."); }
            catch(JsonException) { }
            cases.Add(("inherited-generic-init",json,null));
        }
        ResetCounts();
        return cases;
    }
    public static void VerifyConstructorCounts()
    {
        if(InheritedInitBase<int>.Constructions!=6 || InheritedInitDerived.DerivedConstructions!=4 || InheritedRecordBase<int>.Constructions!=2)
            throw new Exception("Accepted inherited init requests must construct once; invalid input must not construct.");
    }
    private static void ResetCounts()
    {
        InheritedInitBase<int>.Constructions=0;
        InheritedInitDerived.DerivedConstructions=0;
        InheritedRecordBase<int>.Constructions=0;
    }
}
