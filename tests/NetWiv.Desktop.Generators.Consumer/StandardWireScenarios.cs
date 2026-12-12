using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;

internal sealed record StandardScalars(DateOnly Date, TimeOnly Time, TimeSpan Duration, Uri Uri, char Character,
    DateOnly? OptionalDate, Uri? OptionalUri);
internal sealed record StandardCollections(IList<long?> Mutable, IReadOnlyList<DateOnly> Readonly,
    IEnumerable<StandardScalars?> Sequence, ICollection<char> Collection, IReadOnlyCollection<Uri?> ReadonlyCollection,
    HashSet<TimeSpan> Set);

[JsonSerializable(typeof(StandardScalars))]
[JsonSerializable(typeof(StandardCollections))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, GenerationMode = JsonSourceGenerationMode.Metadata)]
internal partial class StandardOracle : JsonSerializerContext;

internal static class StandardEndpoints
{
    public static int EnumeratorsDisposed;
    [DesktopEndpoint("standard-output-sequence")] internal static IEnumerable<DateOnly?> Output(bool value) => Enumerate();
    private static IEnumerable<DateOnly?> Enumerate()
    {
        try { yield return DateOnly.MinValue; yield return null; yield return DateOnly.MaxValue; }
        finally { EnumeratorsDisposed++; }
    }
    [DesktopEndpoint("standard-scalars")] internal static StandardScalars Scalars(StandardScalars value) => value;
    [DesktopEndpoint("standard-collections")] internal static StandardCollections Collections(StandardCollections value) => value;
    [DesktopEndpoint("standard-date")] internal static DateOnly Date(DateOnly value) => value;
    [DesktopEndpoint("standard-time")] internal static TimeOnly Time(TimeOnly value) => value;
    [DesktopEndpoint("standard-duration")] internal static TimeSpan Duration(TimeSpan value) => value;
    [DesktopEndpoint("standard-uri")] internal static Uri Uri(Uri value) => value;
    [DesktopEndpoint("standard-char")] internal static char Character(char value) => value;
    [DesktopEndpoint("standard-nullable")] internal static IReadOnlyList<Uri?>? Nullable(IReadOnlyList<Uri?>? value) => value;
    [DesktopEndpoint("standard-surrogate")] internal static char Surrogate(bool value) => '\ud800';
}

internal static class StandardWireScenarios
{
    public const int Results = 31;
    public const string Scalars = """{"date":"2024-02-29","time":"23:59:59.1234567","duration":"-1.02:03:04.0000001","uri":"../a%20b?q=x#part","character":"한","optionalDate":null,"optionalUri":null}""";
    public static readonly string Collections = """{"mutable":["1",null,"-2"],"readonly":["0001-01-01","9999-12-31"],"sequence":[null,SCALAR],"collection":["a","\u0000"],"readonlyCollection":[null,"./relative","https://example.test/a%2fb"],"set":["00:00:01","00:00:01","-00:00:02"]}""".Replace("SCALAR", Scalars, StringComparison.Ordinal);
    public static void Permit(EndpointPermissions permissions)
    {
        foreach (var id in new[] { "scalars", "collections", "date", "time", "duration", "uri", "char", "nullable", "surrogate", "output-sequence" })
            permissions.AllowLocal("standard-" + id);
    }
    public static void Enqueue(Action<string, string, string> send)
    {
        send("standard-output-sequence", "standard-output-sequence", "true");
        send("standard-scalars", "standard-scalars", Scalars);
        send("standard-collections", "standard-collections", Collections);
        send("standard-date-min", "standard-date", "\"0001-01-01\"");
        send("standard-date-max", "standard-date", "\"9999-12-31\"");
        send("standard-time-min", "standard-time", "\"00:00:00\"");
        send("standard-time-max", "standard-time", "\"23:59:59.9999999\"");
        send("standard-duration-min", "standard-duration", "\"-10675199.02:48:05.4775808\"");
        send("standard-duration-max", "standard-duration", "\"10675199.02:48:05.4775807\"");
        send("standard-uri-original", "standard-uri", "\"HTTP://EXAMPLE.test/a%2fb\"");
        send("standard-uri-empty", "standard-uri", "\"\"");
        send("standard-char-null", "standard-char", "\"\\u0000\"");
        send("standard-nullable", "standard-nullable", "null");
        send("bad-standard-date-leap", "standard-date", "\"2025-02-29\"");
        send("bad-standard-date-format", "standard-date", "\"2024/02/29\"");
        send("bad-standard-time-hour", "standard-time", "\"24:00:00\"");
        send("bad-standard-time-fraction", "standard-time", "\"12:34:56.12345678\"");
        send("bad-standard-time-shape", "standard-time", "123456");
        send("bad-standard-duration-format", "standard-duration", "\"P1D\"");
        send("bad-standard-duration-overflow", "standard-duration", "\"10675200.00:00:00\"");
        send("bad-standard-uri", "standard-uri", "\"http://[\"");
        send("bad-standard-uri-null", "standard-uri", "null");
        send("bad-standard-char-empty", "standard-char", "\"\"");
        send("bad-standard-char-multiple", "standard-char", "\"ab\"");
        send("bad-standard-char-pair", "standard-char", "\"\\ud83d\\ude00\"");
        send("bad-standard-char-shape", "standard-char", "65");
        send("bad-standard-surrogate-output", "standard-surrogate", "true");
        send("bad-standard-collection-number", "standard-collections", Collections.Replace("[\"1\",null,\"-2\"]", "[1,null,2]", StringComparison.Ordinal));
        send("bad-standard-collection-null", "standard-collections", Collections.Replace("[\"0001-01-01\",\"9999-12-31\"]", "null", StringComparison.Ordinal));
        send("bad-standard-collection-element", "standard-collections", Collections.Replace(Scalars, "{}", StringComparison.Ordinal));
        send("bad-standard-collection-shape", "standard-nullable", "{}");
    }

    public static void Verify(Func<string, JsonElement> value, Func<string, bool> failed)
    {
        var actual = value("standard-scalars");
        Check(actual.GetProperty("character").GetString() == "\ud55c", "BMP character input is preserved without encoding replacement.");
        var sequence = value("standard-output-sequence");
        Check(sequence.GetArrayLength() == 3 && sequence[0].GetString() == "0001-01-01" && sequence[1].ValueKind == JsonValueKind.Null && sequence[2].GetString() == "9999-12-31" && StandardEndpoints.EnumeratorsDisposed == 1, "Output IEnumerable is enumerated and disposed exactly once.");
        var parsed = JsonSerializer.Deserialize(Scalars, StandardOracle.Default.StandardScalars)!;
        using var expected = JsonSerializer.SerializeToDocument(parsed, StandardOracle.Default.StandardScalars);
        Check(actual.GetRawText() == expected.RootElement.GetRawText(), "Standard scalar formats match the static serializer oracle.");
        var collections = value("standard-collections");
        Check(collections.GetProperty("mutable")[0].GetString() == "1" && collections.GetProperty("mutable")[1].ValueKind == JsonValueKind.Null,
            "Interface list input retains exact nullable decimal strings.");
        Check(collections.GetProperty("readonly")[0].GetString() == "0001-01-01" && collections.GetProperty("readonly")[1].GetString() == "9999-12-31", "Readonly interface collection boundaries survive.");
        Check(collections.GetProperty("sequence")[0].ValueKind == JsonValueKind.Null && collections.GetProperty("sequence")[1].GetProperty("date").GetString() == "2024-02-29" && collections.GetProperty("collection")[1].GetString() == "\0", "Nested nullable elements and char collections survive.");
        Check(collections.GetProperty("readonlyCollection")[2].GetString() == "https://example.test/a%2fb", "URI collections retain OriginalString.");
        var set = collections.GetProperty("set").EnumerateArray().Select(item => item.GetString()).ToHashSet(StringComparer.Ordinal);
        Check(set.SetEquals(new[] { "00:00:01", "-00:00:02" }), "HashSet input follows CLR default equality; JSON input duplicates are accepted and collapse.");
        Check(value("standard-date-min").GetString() == DateOnly.MinValue.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) &&
            value("standard-date-max").GetString() == DateOnly.MaxValue.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "Date bounds.");
        Check(value("standard-time-min").GetString() == "00:00:00" && value("standard-time-max").GetString() == "23:59:59.9999999", "Time tick bounds.");
        Check(value("standard-duration-min").GetString() == TimeSpan.MinValue.ToString("c", CultureInfo.InvariantCulture) &&
            value("standard-duration-max").GetString() == TimeSpan.MaxValue.ToString("c", CultureInfo.InvariantCulture), "Duration range including negative minimum.");
        Check(value("standard-uri-original").GetString() == "HTTP://EXAMPLE.test/a%2fb" && value("standard-uri-empty").GetString() == "", "URI serialization preserves source spelling and empty relative reference.");
        Check(value("standard-char-null").GetString() == "\0" && value("standard-nullable").ValueKind == JsonValueKind.Null, "NUL char and nullable root.");
        foreach (var id in new[] { "date-leap", "date-format", "time-hour", "time-fraction", "time-shape", "duration-format", "duration-overflow", "uri", "uri-null", "char-empty", "char-multiple", "char-pair", "char-shape", "surrogate-output", "collection-number", "collection-null", "collection-element", "collection-shape" })
            Check(failed("bad-standard-" + id), "Invalid standard wire value must fail: " + id);
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
