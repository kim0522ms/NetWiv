using System.Text.Json;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Fact]
    public void ManyIndependentRootsShareOneConsistentContract()
    {
        var records = Enumerable.Range(0, 150).Select(i => $"public sealed record Data{i}(int Value);");
        var methods = Enumerable.Range(0, 150).Select(i =>
            $"[DesktopEndpoint(\"op{i}\")] public static Data{i} Run{i}(Data{i} x) => x;");
        var app = Run("using NetWiv.Desktop; " + string.Join("\n", records) +
            "public class Operations {" + string.Join("\n", methods) + "}");
        Assert.Empty(app.Diagnostics);
        using var contract = Contract(app);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        Assert.Equal(150, schema.RootElement.GetProperty("endpoints").GetArrayLength());
        Assert.Equal(300, schema.RootElement.GetProperty("definitions").EnumerateObject().Count());
    }

    [Fact]
    public void ImportsOnlyExplicitModulesAndChecksCombinedIds()
    {
        var module = Run("""
            using NetWiv.Desktop;
            [assembly: EventPayload("changed", typeof(int))]
            public static class Feature {
                [DesktopEndpoint("save")] public static void Save(int id, string? title) { }
                [DesktopEndpoint("ping")] public static int Ping() => 1;
                [DesktopEndpoint("private")] internal static int Hidden(int x) => x;
            }
            """);
        Assert.Empty(module.Diagnostics);
        using var image = new MemoryStream();
        var emitted = module.Compilation.WithAssemblyName("FeatureAssembly").Emit(image);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        var reference = MetadataReference.CreateFromImage(image.ToArray());
        const string imports = "using NetWiv.Desktop; [assembly: ImportDesktopEndpoints(typeof(Feature))]";
        var app = Run(imports + "[assembly: ImportDesktopEndpoints(typeof(Feature))]", reference);
        Assert.Empty(app.Diagnostics);
        Assert.DoesNotContain(app.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(app);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var endpoints = schema.RootElement.GetProperty("endpoints");
        Assert.Equal(2, endpoints.GetArrayLength());
        var save = endpoints.EnumerateArray().Single(e => e.GetProperty("id").GetString() == "save");
        Assert.Equal(2, save.GetProperty("request").GetProperty("required").GetArrayLength());
        Assert.Equal("null", save.GetProperty("result").GetProperty("type").GetString());
        Assert.True(schema.RootElement.GetProperty("events").TryGetProperty("changed", out _));
        Assert.Contains("global::Feature.@Save", string.Join("\n", app.Sources));
        Assert.DoesNotContain("global::Feature.", string.Join("\n", Run("", reference).Sources));
        Assert.Contains(Run(imports + "[assembly: EventPayload(\"changed\", typeof(bool))]", reference).Diagnostics,
            d => d.Id == "NWD003");
        Assert.Contains(Run(imports + """
            public class More { [DesktopEndpoint("ping")] public static int Run() => 2; }
            """, reference).Diagnostics, d => d.Id == "NWD002");
    }
}
