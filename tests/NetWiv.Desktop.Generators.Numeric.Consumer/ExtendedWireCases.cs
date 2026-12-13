using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;

internal sealed class WideDto<T>
{
    public T First { get; init; } = default!;
    public int Second { get; init; } = 2;
    public int Third { get; init; } = 3;
    public int Fourth { get; init; } = 4;
    public int Fifth { get; init; } = 5;
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}

[DesktopWireConverter(typeof(string), typeof(CodeConverter))]
internal readonly record struct CodeValue(string Text);
internal static class CodeConverter
{
    public static CodeValue FromWire(string text) => new(text.ToUpperInvariant());
    public static string ToWire(CodeValue value) => value.Text;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind"), JsonDerivedType(typeof(BirdDto), "bird")]
internal abstract record AnimalDto;
[JsonPolymorphic(TypeDiscriminatorPropertyName = "species"), JsonDerivedType(typeof(SparrowDto), 1)]
internal abstract record BirdDto : AnimalDto;
internal sealed record SparrowDto(string Name) : BirdDto;

internal static class ExtendedWireCases
{
    [DesktopEndpoint("wide.init")] internal static WideDto<int> Wide(WideDto<int> input) => input;
    [DesktopEndpoint("wire.any")] internal static object Echo(object input) => input;
    [DesktopEndpoint("wire.code")] internal static CodeValue Code(CodeValue input) => input;
    [DesktopEndpoint("wire.tagged")] internal static AnimalDto Tagged(AnimalDto input) => input;

    public static IEnumerable<(string, string, JsonElement?)> Build()
    {
        static JsonElement Expected(string json)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        yield return ("wide.init", """{"first":8,"fourth":0,"unknown":[1]}""",
            Expected("""{"first":8,"second":2,"third":3,"fourth":0,"fifth":5,"unknown":[1]}"""));
        yield return ("wide.init", "{}", Expected("""{"first":0,"second":2,"third":3,"fourth":4,"fifth":5}"""));
        const string any = """{"test":[1,true,null,"text"]}""";
        yield return ("wire.any", any, Expected(any));
        yield return ("wire.code", "\"hello\"", Expected("\"HELLO\""));
        const string tagged = """{"kind":"bird","species":1,"name":"sparrow"}""";
        yield return ("wire.tagged", tagged, Expected(tagged));
        yield return ("wire.tagged", """{"kind":"bird","name":"sparrow"}""", null);
        yield return ("wire.tagged", """{"kind":"bird","species":1,"species":1,"name":"sparrow"}""", null);
    }
}
