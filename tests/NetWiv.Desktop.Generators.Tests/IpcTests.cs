using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    private sealed class SeedText(string value) : AdditionalText
    {
        public override string Path => "ipc.seed";
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(value);
    }

    private static readonly CSharpParseOptions OpaqueOptions = new(LanguageVersion.CSharp12, preprocessorSymbols: ["NETWIV_OPAQUE_IPC"]);
    private const string Feature = """
        using NetWiv.Desktop;
        [assembly: EventPayload("inspectReport", typeof(Report))]
        public record Report([property: IpcField] string InspectReport, string PublicLabel);
        public static class Feature {
            [DesktopEndpoint("inspectReport")] public static Report Echo(Report input) => input;
        }
        """;

    [Theory]
    [InlineData("PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase")]
    [InlineData("JsonSerializerDefaults.Web, GenerationMode=JsonSourceGenerationMode.Metadata")]
    public void SharedContextUsesPrivateIpcKeysOnlyInOpaqueBuilds(string options)
    {
        var source = ContextBase + $$"""
            [JsonSourceGenerationOptions({{options}})]
            [JsonSerializable(typeof(Report))]
            sealed class Shared : StaticContext { public static Shared Default { get; } = new(); }
            public record Item([property:IpcField("ipcKey"), JsonPropertyName("stored_key")] string Key, string Label);
            public record Report(Item[] Items);
            static class C {
                [DesktopEndpoint("read", JsonContext=typeof(Shared))] internal static Report Echo(Report value) => value;
            }
            """;
        var result = RunWithSeed(OpaqueOptions, source, Convert.ToBase64String(new byte[32]));
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        using var map = JsonDocument.Parse(contract.RootElement.GetProperty("identities").GetString()!);
        var wire = map.RootElement.GetProperty("fields").GetProperty("ipcKey").GetString()!;
        var schema = contract.RootElement.GetProperty("schema").GetString()!;
        Assert.Contains(wire, schema);
        Assert.Contains("label", schema);
        Assert.DoesNotContain("stored_key", schema);
        using var named = Contract(Run(source));
        Assert.Contains("stored_key", named.RootElement.GetProperty("schema").GetString()!);
        using var namedMap = JsonDocument.Parse(named.RootElement.GetProperty("identities").GetString()!);
        Assert.Equal("stored_key", namedMap.RootElement.GetProperty("fields").GetProperty("ipcKey").GetString());
        Assert.DoesNotContain("stored_key", map.RootElement.GetProperty("fields").GetRawText());
    }

    [Fact]
    public void RejectsAmbiguousFieldAliasesInBothModes()
    {
        var conflict = Feature.Replace("string PublicLabel", "[property: IpcField(\"inspectReport\")] string PublicLabel", StringComparison.Ordinal);
        Assert.Contains(Run(conflict).Diagnostics, d => d.Id == "NWD005");
        Assert.Contains(RunWithSeed(OpaqueOptions, conflict, Convert.ToBase64String(new byte[32])).Diagnostics,
            d => d.Id == "NWD005");
    }

    [Fact]
    public void OpaqueUsesDistinctDomainsAndOneVersionedContract()
    {
        var seed = Convert.ToBase64String(new byte[32]);
        var result = RunWithSeed(OpaqueOptions, Feature, seed);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        using var map = JsonDocument.Parse(contract.RootElement.GetProperty("identities").GetString()!);
        var ids = new[] { "commands", "events", "fields" }.Select(kind =>
            map.RootElement.GetProperty(kind).GetProperty("inspectReport").GetString()!).ToArray();
        Assert.Equal(3, ids.Distinct().Count());
        var schema = contract.RootElement.GetProperty("schema").GetString()!;
        Assert.DoesNotContain("inspectReport", schema);
        Assert.Contains("publicLabel", schema);
        foreach (var id in ids)
        {
            Assert.Equal(22, id.Length);
            Assert.Contains(id, schema);
            Assert.Contains(result.Sources, s => s.Contains(id, StringComparison.Ordinal));
        }
        string Generate(string source, string key)
        {
            using var other = Contract(RunWithSeed(OpaqueOptions, source, key));
            return other.RootElement.GetProperty("identities").GetString()!;
        }
        Assert.Equal(map.RootElement.GetRawText(), Generate(Feature, seed));
        Assert.NotEqual(map.RootElement.GetRawText(), Generate(Feature, Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray())));
        Assert.DoesNotContain(map.RootElement.GetProperty("fingerprint").GetString()!,
            Generate(Feature.Replace("string PublicLabel", "int PublicLabel", StringComparison.Ordinal), seed));
    }

    [Fact]
    public void RejectsMissingSeedAndStalePermissionReferences()
    {
        Assert.Contains(Run(OpaqueOptions, Feature).Diagnostics, d => d.Id == "NWD005");
        Assert.Contains(RunWithSeed(OpaqueOptions, Feature, "bad").Diagnostics, d => d.Id == "NWD005");
        var result = RunWithSeed(OpaqueOptions, Feature + """
            public class Access {
                public void Deny(EndpointPermissions p) => p.DenyBackend("role", "inspectReport");
            }
            """, Convert.ToBase64String(new byte[32]));
        Assert.Contains(result.Diagnostics, d => d.Id == "NWD005" && d.Location.IsInSource);
        Assert.Empty(Run(Feature).Diagnostics);
    }

    [Fact]
    public void OpaqueModuleOrderDoesNotChangeTheHostContract()
    {
        static MetadataReference Module(string name)
        {
            var module = Run($"using NetWiv.Desktop; public class {name} {{ [DesktopEndpoint(\"invoke{name}\")] public static int Read() => 1; }}");
            using var image = new MemoryStream();
            Assert.True(module.Compilation.WithAssemblyName(name).Emit(image).Success);
            return MetadataReference.CreateFromImage(image.ToArray());
        }
        var a = Module("First");
        var b = Module("Second");
        string Generate(string first, string second)
        {
            var source = $"using NetWiv.Desktop; [assembly:ImportDesktopEndpoints(typeof({first}))] [assembly:ImportDesktopEndpoints(typeof({second}))]";
            var result = RunWithSeed(OpaqueOptions, source, Convert.ToBase64String(new byte[32]), a, b);
            Assert.Empty(result.Diagnostics);
            using var json = Contract(result);
            return json.RootElement.GetProperty("identities").GetString()!;
        }
        Assert.Equal(Generate("First", "Second"), Generate("Second", "First"));
    }
}
