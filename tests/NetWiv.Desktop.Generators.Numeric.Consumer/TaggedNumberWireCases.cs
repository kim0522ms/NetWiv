using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using NetWiv.Desktop;

[JsonPolymorphic(TypeDiscriminatorPropertyName="kind")]
[JsonDerivedType(typeof(TaggedNumberDefault),"default")]
[JsonDerivedType(typeof(TaggedNumberVariant),"variant")]
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString|JsonNumberHandling.WriteAsString)]
internal abstract class TaggedNumberRoot
{
    public int Inherited {get;set;}
    [JsonNumberHandling(JsonNumberHandling.Strict)] public int StrictMember {get;set;}
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString|JsonNumberHandling.WriteAsString)] public int StringMember {get;set;}
    public int[] Numbers {get;set;}=[];
    public TaggedNestedNumber Nested {get;set;}=new();
}
internal sealed class TaggedNestedNumber { public int Value {get;set;} }
internal sealed class TaggedNumberDefault : TaggedNumberRoot { public long Value {get;set;} }
[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString|JsonNumberHandling.WriteAsString)]
internal sealed class TaggedNumberVariant : TaggedNumberRoot { public long Value {get;set;} }
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,NumberHandling=JsonNumberHandling.Strict,
    GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TaggedNumberRoot))]
[JsonSerializable(typeof(TaggedNumberDefault))]
[JsonSerializable(typeof(TaggedNumberVariant))]
internal partial class TaggedNumberStrictContext : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,NumberHandling=JsonNumberHandling.AllowReadingFromString|JsonNumberHandling.WriteAsString,
    GenerationMode=JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(TaggedNumberRoot))]
internal partial class TaggedNumberStringContext : JsonSerializerContext;
internal static class TaggedNumberCommands
{
    [DesktopEndpoint("tagged-number-strict",JsonContext=typeof(TaggedNumberStrictContext))] internal static TaggedNumberRoot Strict(TaggedNumberRoot value)=>value;
    [DesktopEndpoint("tagged-number-string",JsonContext=typeof(TaggedNumberStringContext))] internal static TaggedNumberRoot String(TaggedNumberRoot value)=>value;
    [DesktopEndpoint("tagged-number-direct-default",JsonContext=typeof(TaggedNumberStrictContext))] internal static TaggedNumberDefault Direct(TaggedNumberDefault value)=>value;
    [DesktopEndpoint("tagged-number-direct-variant",JsonContext=typeof(TaggedNumberStrictContext))] internal static TaggedNumberVariant Variant(TaggedNumberVariant value)=>value;
}
internal static class TaggedNumberCases
{
    public static void CheckOracles()
    {
        const string values="\"inherited\":1,\"strictMember\":2,\"stringMember\":3,\"value\":4";
        var ordinary=RoundTrip("{\"kind\":\"default\","+values+"}",TaggedNumberStrictContext.Default.TaggedNumberRoot);
        var variant=RoundTrip("{\"kind\":\"variant\","+values+"}",TaggedNumberStrictContext.Default.TaggedNumberRoot);
        if(ordinary.GetProperty("inherited").ValueKind!=JsonValueKind.Number || ordinary.GetProperty("value").ValueKind!=JsonValueKind.Number ||
            ordinary.GetProperty("stringMember").ValueKind!=JsonValueKind.String || ordinary.GetProperty("strictMember").ValueKind!=JsonValueKind.Number)
            throw new Exception("Tagged root number-policy precedence differs: "+ordinary.GetRawText());
        if(variant.GetProperty("inherited").ValueKind!=JsonValueKind.String || variant.GetProperty("value").ValueKind!=JsonValueKind.String ||
            variant.GetProperty("strictMember").ValueKind!=JsonValueKind.Number)
            throw new Exception("Tagged variant number-policy precedence differs: "+variant.GetRawText());
    }
    private static JsonElement RoundTrip<T>(string json,JsonTypeInfo<T> info)=>JsonSerializer.SerializeToElement(JsonSerializer.Deserialize(json,info)!,info);
    public static List<(string Endpoint,string Json,JsonElement? Expected)> Build()
    {
        var cases=new List<(string Endpoint,string Json,JsonElement? Expected)>();
        void Add<T>(string endpoint,string json,JsonTypeInfo<T> info)
        {
            JsonElement? expected;
            try { expected=RoundTrip(json,info); }
            catch(JsonException) { expected=null; }
            cases.Add((endpoint,json,expected));
        }
        const string numeric="\"inherited\":1,\"strictMember\":2,\"stringMember\":3,\"value\":9223372036854775807,\"numbers\":[4,5],\"nested\":{\"value\":6}";
        const string strings="\"inherited\":\"1\",\"strictMember\":2,\"stringMember\":\"3\",\"value\":\"9223372036854775807\",\"numbers\":[\"4\",\"5\"],\"nested\":{\"value\":6}";
        Add("tagged-number-strict","{\"kind\":\"default\","+numeric+"}",TaggedNumberStrictContext.Default.TaggedNumberRoot);
        Add("tagged-number-strict","{\"kind\":\"variant\","+strings+"}",TaggedNumberStrictContext.Default.TaggedNumberRoot);
        Add("tagged-number-strict","{\"kind\":\"default\","+strings+"}",TaggedNumberStrictContext.Default.TaggedNumberRoot);
        Add("tagged-number-strict","{\"kind\":\"variant\","+strings.Replace("\"strictMember\":2","\"strictMember\":\"2\"",StringComparison.Ordinal)+"}",TaggedNumberStrictContext.Default.TaggedNumberRoot);
        Add("tagged-number-strict","{\"kind\":\"variant\","+strings.Replace("\"9223372036854775807\"","\"9223372036854775808\"",StringComparison.Ordinal)+"}",TaggedNumberStrictContext.Default.TaggedNumberRoot);
        Add("tagged-number-strict","{\"kind\":\"unknown\","+numeric+"}",TaggedNumberStrictContext.Default.TaggedNumberRoot);
        Add("tagged-number-string","{\"kind\":\"default\","+strings.Replace("\"nested\":{\"value\":6}","\"nested\":{\"value\":\"6\"}",StringComparison.Ordinal)+"}",TaggedNumberStringContext.Default.TaggedNumberRoot);
        Add("tagged-number-string","{\"kind\":\"variant\","+numeric+"}",TaggedNumberStringContext.Default.TaggedNumberRoot);
        Add("tagged-number-direct-default","{"+numeric+"}",TaggedNumberStrictContext.Default.TaggedNumberDefault);
        Add("tagged-number-direct-variant","{"+strings+"}",TaggedNumberStrictContext.Default.TaggedNumberVariant);
        return cases;
    }
}
