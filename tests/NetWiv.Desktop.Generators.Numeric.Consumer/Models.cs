using System.Text.Json.Serialization;
using NetWiv.Desktop;

internal sealed class NumericEnvelope
{
    public int Regular {get;set;}
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public int Read {get;set;}
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)] public int Write {get;set;}
    [JsonNumberHandling((JsonNumberHandling)3)] public int Both {get;set;}
    [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)] public double Named {get;set;}
    [JsonNumberHandling((JsonNumberHandling)7)] public double All {get;set;}
    [JsonNumberHandling(JsonNumberHandling.Strict)] public long Exact {get;set;}
    [JsonNumberHandling((JsonNumberHandling)3)] public IReadOnlyList<int?> List {get;set;} = [];
    [JsonNumberHandling((JsonNumberHandling)3)] public Dictionary<string,decimal> Map {get;set;} = [];
    public NumericNested Nested {get;set;} = new();
    public NumericPlain Child {get;set;} = new();
    public NumericDerived Derived {get;set;} = new();
}
[JsonNumberHandling(JsonNumberHandling.WriteAsString)] internal sealed class NumericNested { public int Value {get;set;} }
internal sealed class NumericPlain { public int Value {get;set;} }
[JsonNumberHandling(JsonNumberHandling.WriteAsString)] internal class NumericBase { public int Base {get;set;} }
internal sealed class NumericDerived : NumericBase { public int Own {get;set;} }
internal enum Basic { First=1, Alias=1, Second=2 }
[Flags] internal enum Bits { One=1, Two=2 }
[JsonConverter(typeof(JsonStringEnumConverter<Attributed>))] internal enum Attributed { A=1, B=2 }
internal sealed record EnumEnvelope(Basic Default, [property:JsonConverter(typeof(JsonStringEnumConverter<Basic>))] Basic Member,
    Bits Flags, Attributed Attributed, Basic? Optional);
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)0)]
[JsonSerializable(typeof(NumericEnvelope))][JsonSerializable(typeof(double))]
internal partial class Number0 : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)1)]
[JsonSerializable(typeof(NumericEnvelope))][JsonSerializable(typeof(double))]
internal partial class Number1 : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)2)]
[JsonSerializable(typeof(NumericEnvelope))][JsonSerializable(typeof(double))]
internal partial class Number2 : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)3)]
[JsonSerializable(typeof(NumericEnvelope))][JsonSerializable(typeof(double))]
internal partial class Number3 : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)4)]
[JsonSerializable(typeof(NumericEnvelope))][JsonSerializable(typeof(double))]
internal partial class Number4 : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)5)]
[JsonSerializable(typeof(NumericEnvelope))][JsonSerializable(typeof(double))]
internal partial class Number5 : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)6)]
[JsonSerializable(typeof(NumericEnvelope))][JsonSerializable(typeof(double))]
internal partial class Number6 : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)7)]
[JsonSerializable(typeof(NumericEnvelope))][JsonSerializable(typeof(double))]
internal partial class Number7 : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter=true)]
[JsonSerializable(typeof(EnumEnvelope))]
[JsonSerializable(typeof(EnumContainers))]
internal partial class EnumNamed : JsonSerializerContext;
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter=false)]
[JsonSerializable(typeof(EnumEnvelope))]
[JsonSerializable(typeof(EnumContainers))]
internal partial class EnumNumeric : JsonSerializerContext;
internal static class Commands {
[DesktopEndpoint("number0",JsonContext=typeof(Number0))] internal static NumericEnvelope N0(NumericEnvelope value) => value;
[DesktopEndpoint("float0",JsonContext=typeof(Number0))] internal static double F0(double value) => value;
[DesktopEndpoint("number1",JsonContext=typeof(Number1))] internal static NumericEnvelope N1(NumericEnvelope value) => value;
[DesktopEndpoint("float1",JsonContext=typeof(Number1))] internal static double F1(double value) => value;
[DesktopEndpoint("number2",JsonContext=typeof(Number2))] internal static NumericEnvelope N2(NumericEnvelope value) => value;
[DesktopEndpoint("float2",JsonContext=typeof(Number2))] internal static double F2(double value) => value;
[DesktopEndpoint("number3",JsonContext=typeof(Number3))] internal static NumericEnvelope N3(NumericEnvelope value) => value;
[DesktopEndpoint("float3",JsonContext=typeof(Number3))] internal static double F3(double value) => value;
[DesktopEndpoint("number4",JsonContext=typeof(Number4))] internal static NumericEnvelope N4(NumericEnvelope value) => value;
[DesktopEndpoint("float4",JsonContext=typeof(Number4))] internal static double F4(double value) => value;
[DesktopEndpoint("number5",JsonContext=typeof(Number5))] internal static NumericEnvelope N5(NumericEnvelope value) => value;
[DesktopEndpoint("float5",JsonContext=typeof(Number5))] internal static double F5(double value) => value;
[DesktopEndpoint("number6",JsonContext=typeof(Number6))] internal static NumericEnvelope N6(NumericEnvelope value) => value;
[DesktopEndpoint("float6",JsonContext=typeof(Number6))] internal static double F6(double value) => value;
[DesktopEndpoint("number7",JsonContext=typeof(Number7))] internal static NumericEnvelope N7(NumericEnvelope value) => value;
[DesktopEndpoint("float7",JsonContext=typeof(Number7))] internal static double F7(double value) => value;
[DesktopEndpoint("enum-named",JsonContext=typeof(EnumNamed))] internal static EnumEnvelope Named(EnumEnvelope value) => value;
[DesktopEndpoint("enum-numeric",JsonContext=typeof(EnumNumeric))] internal static EnumEnvelope Numeric(EnumEnvelope value) => value;
}

internal sealed record NumericWidths(byte Byte, sbyte Signed, short Short, ushort UShort, int Int, uint UInt, long Long, ulong ULong, decimal Decimal, float Float, double Double);
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, NumberHandling=(JsonNumberHandling)3)]
[JsonSerializable(typeof(NumericWidths))]
internal partial class Widths : JsonSerializerContext;
internal static class WidthCommands { [DesktopEndpoint("widths",JsonContext=typeof(Widths))] internal static NumericWidths Echo(NumericWidths value) => value; }

internal sealed record EnumContainers(Attributed Direct, Attributed[] Array, List<Attributed> List,
    Dictionary<string,Attributed> Map, List<Attributed?> Nullable, Attributed? Optional,
    List<Basic> Plain, HashSet<Attributed?> Set, Attributed?[] NullableArray);
internal static class ContainerCommands
{
    [DesktopEndpoint("enum-containers-numeric",JsonContext=typeof(EnumNumeric))] internal static EnumContainers Numeric(EnumContainers value)=>value;
    [DesktopEndpoint("enum-containers-named",JsonContext=typeof(EnumNamed))] internal static EnumContainers Named(EnumContainers value)=>value;
}
