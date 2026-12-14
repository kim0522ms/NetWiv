using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NetWiv.Desktop.Generators;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Theory]
    [InlineData("public async void Run(bool args) { await System.Threading.Tasks.Task.Yield(); }", "NWD001")]
    [InlineData("public static int Run([Body, FromServices] System.ReadOnlyMemory<byte> body) => 1;", "NWD001")]
    [InlineData("public static T Run<T>(T args) => args;", "NWD001")]
    [InlineData("public static int Run(int args = 1) => args;", "NWD001")]
    [InlineData("public static System.IO.Stream Run(System.IO.Stream a, System.IO.Stream b) => a;", "NWD001")]
    [InlineData("public static int Run([Body] byte[] body) => 0;", "NWD001")]
    [InlineData("public static int Run([Body] System.ReadOnlyMemory<byte> a, [Body] System.ReadOnlyMemory<byte> b) => 0;", "NWD001")]
    [InlineData("public static int Run([Body] System.ReadOnlyMemory<byte> a, System.IO.Stream b) => 0;", "NWD001")]
    public void RejectsUnsupportedSignaturesAndTypes(string method, string id)
    {
        var result = Run("using NetWiv.Desktop; public class Commands { [DesktopEndpoint(\"test\")] " + method + " }");
        Assert.Contains(result.Diagnostics, d => d.Id == id);
    }

    [Fact]
    public void RejectsDuplicateIdsAndUnmappedSerializationDtos()
    {
        Assert.Contains(Run("""
            using NetWiv.Desktop;
            public static class C {
                [DesktopEndpoint("same")] public static bool A(bool x) => x;
                [DesktopEndpoint("same")] public static bool B(bool x) => x;
            }
            """).Diagnostics, d => d.Id == "NWD002");
        Assert.Contains(Run("""
            using NetWiv.Desktop;
            public abstract class Dto { public int Value {get;set;} }
            public static class C { [DesktopEndpoint("test")] public static Dto A(Dto x) => x; }
            """).Diagnostics, d => d.Id == "NWD003");
        var ignored = Run("""
            using NetWiv.Desktop;
            public sealed record Dto([property:System.Text.Json.Serialization.JsonIgnore] int Value);
            public static class C { [DesktopEndpoint("test")] public static Dto A(Dto x) => x; }
            """);
        Assert.Empty(ignored.Diagnostics);
        Assert.DoesNotContain(ignored.Compilation.GetDiagnostics(), diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void EmitsMatchingCodecTypescriptAndSchemaIncludingStreams()
    {
        var result = Run("""
            #nullable enable
            using System; using System.IO; using System.Threading; using System.Threading.Tasks; using System.Collections.Generic;
            using NetWiv.Desktop;
            public enum State { First, Second }
            public sealed record Request(long Id, ulong Unsigned, State State, string? Name, int? Optional);
            public static class Commands {
                [DesktopEndpoint("test")] public static Task<Request> Run(Request args, EndpointContext context, CancellationToken cancellation) => Task.FromResult(args);
                [DesktopEndpoint("stream")] public static async IAsyncEnumerable<Request> Stream(Request args) { await Task.Yield(); yield return args; }
                [DesktopEndpoint("binary")] public static Stream Binary(Request args) => new MemoryStream();
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        var csharp = result.Sources.Single(s => s.Contains("class DesktopEndpoints", StringComparison.Ordinal));
        Assert.Contains("JsonMetadataServices.CreateValueInfo", csharp);
        Assert.Contains("AddStream<", csharp);
        Assert.Contains("AddBinary<", csharp);
        Assert.DoesNotContain("GetTypeInfo(", csharp);
        var contract = Contract(result);
        var ts = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains("\"id\": DecimalString", ts);
        Assert.Contains("\"name\": string | null", ts);
        Assert.Contains("\"state\": \"First\" | \"Second\"", ts);
        Assert.Contains("defineStreamEndpoint<", ts);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        Assert.Equal("per-node", schema.RootElement.GetProperty("integer64").GetString());
        Assert.Equal("decimal-string", schema.RootElement.GetProperty("defaultInteger64").GetString());
        Assert.Equal(3, schema.RootElement.GetProperty("endpoints").GetArrayLength());
    }

    [Fact]
    public void PluginHooksAreStaticAndScopesAreExplicit()
    {
        var result = Run("""
            using NetWiv.Desktop;
            namespace NetWiv.Desktop.Extensions { public class DesktopPluginRegistry { } }
            public static class Plugins {
                [DesktopPlugin] public static void Register(NetWiv.Desktop.Extensions.DesktopPluginRegistry registry) { }
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Contains(result.Sources, s => s.Contains("global::Plugins.@Register(plugins)", StringComparison.Ordinal));
        Assert.Contains(Run("using NetWiv.Desktop; public static class Plugins { [DesktopPlugin] public static void Register() {} }").Diagnostics,
            d => d.Id == "NWD004");
    }

    [Fact]
    public void EventOnlyContractExportsOutputWithoutRegisteringACommand()
    {
        var result = Run("""
            using NetWiv.Desktop;
            [assembly: EventPayload("progress", typeof(Progress))]
            public sealed record Progress(int Current);
            """);
        Assert.Empty(result.Diagnostics);
        using var contract = Contract(result);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        Assert.Equal(0, schema.RootElement.GetProperty("endpoints").GetArrayLength());
        Assert.Contains("Output", schema.RootElement.GetProperty("events").GetProperty("progress").GetProperty("$ref").GetString());
        Assert.Contains("export interface EventPayloads", contract.RootElement.GetProperty("typescript").GetString());
    }

    [Fact]
    public void GeneratorOutputIsDeterministic()
    {
        const string source = "using NetWiv.Desktop; public static class C { [DesktopEndpoint(\"x\")] public static long Run(long x) => x; }";
        Assert.Equal(Run(source).Sources, Run(source).Sources);
    }

    [Fact]
    public void EmptyCompilationEmitsAnEmptyContractAndRegistration()
    {
        var result = Run("public static class NoEndpoints { }");
        Assert.Empty(result.Diagnostics);
        Assert.Contains(result.Sources, s => s.Contains("class DesktopEndpoints", StringComparison.Ordinal));
        using var contract = Contract(result);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        Assert.Equal(0, schema.RootElement.GetProperty("endpoints").GetArrayLength());
        Assert.DoesNotContain("import ", contract.RootElement.GetProperty("typescript").GetString());
    }

    [Fact]
    public void AllEndpointIdsUseComputedOwnProperties()
    {
        var result = Run("""
            using NetWiv.Desktop;
            public static class C {
                [DesktopEndpoint("__proto__")] public static bool Prototype(bool x) => x;
                [DesktopEndpoint("constructor")] public static bool Constructor(bool x) => x;
                [DesktopEndpoint("toString")] public static bool String(bool x) => x;
            }
            """);
        Assert.Empty(result.Diagnostics);
        using var contract = Contract(result);
        var ts = contract.RootElement.GetProperty("typescript").GetString()!;
        foreach (var id in new[] { "__proto__", "constructor", "toString" }) Assert.Contains("[\"" + id + "\"]: defineEndpoint", ts);
    }

    [Fact]
    public void UploadUsesBorrowedStreamAndTypedJsonResult()
    {
        var result = Run("""
            using NetWiv.Desktop; using System.IO; using System.Threading; using System.Threading.Tasks;
            public static class C {
                [DesktopEndpoint("upload")] public static ValueTask<long> Upload(bool args, Stream body, EndpointContext context, CancellationToken token) => ValueTask.FromResult(3L);
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        var source = result.Sources.Single(s => s.Contains("class DesktopEndpoints", StringComparison.Ordinal));
        Assert.Contains("AddUpload<bool, long>", source);
        Assert.Contains("global::C.@Upload(args, body, context, cancellation)", source);
        Assert.DoesNotContain("body.Dispose", source);
        using var contract = Contract(result);
        Assert.Contains("defineUploadEndpoint<boolean, DecimalString>", contract.RootElement.GetProperty("typescript").GetString());
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        Assert.Equal("upload", schema.RootElement.GetProperty("endpoints")[0].GetProperty("kind").GetString());
        Assert.Equal("binary", schema.RootElement.GetProperty("endpoints")[0].GetProperty("body").GetProperty("type").GetString());
    }

    [Fact]
    public void CombinesStreamedOrBufferedUploadsWithBothStreamingResponses()
    {
        var result = Run("""
            using NetWiv.Desktop; using System; using System.IO; using System.Threading.Tasks;
            using System.Collections.Generic;
            public static class C {
                [DesktopEndpoint("echo")] public static Stream Echo(bool flag, Stream body) => body;
                [DesktopEndpoint("sizes")] public static async IAsyncEnumerable<int> Sizes(Stream body) { await Task.Yield(); yield return 1; }
                [DesktopEndpoint("buffer")] public static ValueTask<Stream> Buffer([Body] ReadOnlyMemory<byte> bytes) => ValueTask.FromResult<Stream>(new MemoryStream(bytes.ToArray()));
                [DesktopEndpoint("count")] public static async IAsyncEnumerable<int> Count([Body] ReadOnlyMemory<byte> bytes) { await Task.Yield(); yield return bytes.Length; }
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        var source = result.Sources.Single(s => s.Contains("class DesktopEndpoints", StringComparison.Ordinal));
        foreach (var api in new[] { "AddUploadBinary", "AddBodyBinary", "AddUploadStream", "AddBodyStream" })
            Assert.Contains(api + "<", source);
        using var contract = Contract(result);
        var ts = contract.RootElement.GetProperty("typescript").GetString();
        Assert.Contains("defineUploadBinaryEndpoint<boolean>", ts);
        Assert.Contains("defineUploadStreamEndpoint<Record<string, never>, number>", ts);
        Assert.Contains("client.uploadBinary(", ts);
        Assert.Contains("client.uploadStream(", ts);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        foreach (var entry in schema.RootElement.GetProperty("endpoints").EnumerateArray())
        {
            Assert.Equal("binary", entry.GetProperty("body").GetProperty("type").GetString());
            Assert.Equal(entry.GetProperty("id").GetString() is "buffer" or "count", entry.GetProperty("body").TryGetProperty("maxBytes", out _));
        }
    }

    [Theory]
    [InlineData("Dictionary")]
    [InlineData("IDictionary")]
    [InlineData("IReadOnlyDictionary")]
    public void StringDictionariesUseExactKeyAndValueContracts(string dictionary)
    {
        var result = Run("""
            #nullable enable
            using NetWiv.Desktop; using System.Collections.Generic;
            public static class C { [DesktopEndpoint("dictionary")] public static
            """ + " " + dictionary + "<string, long?> Echo(" + dictionary + "<string, long?> args) => args; }");
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Sources, source => source.Contains("Dictionary<string, long?>", StringComparison.Ordinal) && source.Contains("StringComparer.Ordinal", StringComparison.Ordinal));
        using var contract = Contract(result);
        Assert.Contains("Readonly<Record<string, DecimalString | null>>", contract.RootElement.GetProperty("typescript").GetString());
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        Assert.Equal("object", schema.RootElement.GetProperty("endpoints")[0].GetProperty("request").GetProperty("type").GetString());
        Assert.True(schema.RootElement.GetProperty("endpoints")[0].GetProperty("request").TryGetProperty("additionalProperties", out _));
    }

    [Fact]
    public void InheritedMembersOverridesAndIncludedFieldsUseTheActualStaticWireShape()
    {
        var result = Run("""
            #nullable enable
            using NetWiv.Desktop; using System.Collections.Generic; using System.Text.Json.Serialization;
            public class Base {
                public virtual string Name { get; set; } = "";
                [JsonInclude] public long BaseField;
                [JsonIgnore] public System.Action? Ignored;
            }
            public sealed class Derived : Base {
                public Derived(IReadOnlyDictionary<string, long?> values) { Values = values; }
                [JsonPropertyName("title")] public override string Name { get; set; } = "";
                [JsonInclude, JsonPropertyName("wire-map")] public readonly IReadOnlyDictionary<string, long?> Values;
                public System.Action? NotIncluded;
            }
            public static class C { [DesktopEndpoint("derived")] public static Derived Echo(Derived args) => args; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        var ts = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains("\"title\": string", ts);
        Assert.Contains("\"baseField\": DecimalString", ts);
        Assert.Contains("\"wire-map\": Readonly<Record<string, DecimalString | null>>", ts);
        Assert.DoesNotContain("notIncluded", ts);
        Assert.DoesNotContain("ignored", ts);
        Assert.DoesNotContain("\"name\"", ts);
    }

    [Fact]
    public void IgnoredOverridesDoNotReintroduceTheBaseMember()
    {
        var result = Run("""
            using NetWiv.Desktop; using System.Text.Json.Serialization;
            public class Base { public virtual string Name { get; set; } = ""; }
            public sealed class Derived : Base { [JsonIgnore] public override string Name { get; set; } = ""; public int Count { get; set; } }
            public static class C { [DesktopEndpoint("derived")] public static Derived Echo(Derived args) => args; }
            """);
        Assert.Empty(result.Diagnostics);
        using var contract = Contract(result);
        Assert.DoesNotContain("\"name\"", contract.RootElement.GetProperty("typescript").GetString());
        Assert.Contains("\"count\": number", contract.RootElement.GetProperty("typescript").GetString());
    }

    [Fact]
    public void ExplicitJsonConstructorControlsIncludedReadonlyFields()
    {
        var result = Run("""
            using NetWiv.Desktop; using System.Text.Json.Serialization;
            public sealed class Dto {
                [JsonInclude] public readonly long Id;
                public string Name { get; set; } = "";
                [JsonConstructor] public Dto(long id) { Id = id; }
                public Dto(long id, string name) { Id = id; Name = name; }
            }
            public static class C { [DesktopEndpoint("dto")] public static Dto Echo(Dto args) => args; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Sources, source => source.Contains("new global::Dto(p_Id)", StringComparison.Ordinal) && source.Contains("if (has_Name) result.@Name = p_Name;", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("public sealed class Dto { public System.Collections.Generic.Dictionary<decimal, string> Values {get;set;} = new(); }")]
    [InlineData("public class Base { public int Value {get;set;} } public sealed class Dto : Base { public new string Value {get;set;} = \"\"; }")]
    [InlineData("public sealed class Dto { [System.Text.Json.Serialization.JsonInclude] private int Hidden; }")]
    [InlineData("[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))] public enum Mode { A } public sealed class Dto { public Mode State {get;set;} }")]
    public void RejectsUnmappedDictionaryKeysHiddenMembersAndFieldAccess(string declaration)
    {
        var result = Run("#nullable enable\nusing NetWiv.Desktop; " + declaration +
            " public static class C { [DesktopEndpoint(\"dto\")] public static Dto Echo(Dto args) => args; }");
        Assert.Contains(result.Diagnostics, d => d.Id == "NWD003");
    }

    private static JsonDocument Contract(Result result)
    {
        const string marker = "// netwiv-desktop-contract-v1:";
        var line = result.Sources.SelectMany(s => s.Split('\n')).Single(s => s.StartsWith(marker, StringComparison.Ordinal));
        return JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(line[marker.Length..])));
    }

    private static Result Run(string source, params MetadataReference[] modules)
        => Run(new CSharpParseOptions(LanguageVersion.CSharp12), source, modules);

    private static Result Run(CSharpParseOptions options, string source, params MetadataReference[] modules)
        => RunWithSeed(options, source, null, modules);

    private static Result RunWithSeed(CSharpParseOptions options, string source, string? seed, params MetadataReference[] modules)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(DesktopEndpointAttribute).Assembly.Location));
        references.AddRange(modules);
        var compilation = CSharpCompilation.Create("GeneratedConsumer", [CSharpSyntaxTree.ParseText(source, options)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DesktopEndpointGenerator()).WithUpdatedParseOptions(options);
        if (seed is not null) driver = driver.AddAdditionalTexts([new SeedText(seed)]);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
        return new Result(generated, diagnostics, driver.GetRunResult().GeneratedTrees.Select(t => t.ToString()).ToArray());
    }
    private sealed record Result(Compilation Compilation, System.Collections.Immutable.ImmutableArray<Diagnostic> Diagnostics, string[] Sources);
}
