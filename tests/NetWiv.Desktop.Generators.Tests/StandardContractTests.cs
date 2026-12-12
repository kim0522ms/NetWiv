using System;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Theory]
    [InlineData("DateOnly", "DateOnly", "date")]
    [InlineData("TimeOnly", "TimeOnly", "dotnet-timeonly")]
    [InlineData("TimeSpan", "TimeSpan", "dotnet-timespan")]
    [InlineData("Uri", "Uri", "dotnet-uri")]
    [InlineData("char", "char", null)]
    public void StandardScalarMappingHasStaticCodecAndMatchingStringContract(string type, string kind, string? format)
    {
        var result = Run("using System; using NetWiv.Desktop; static class C { [DesktopEndpoint(\"x\")] internal static " + type + " Echo(" + type + " value) => value; }");
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        Assert.Contains("defineEndpoint<string, string>", contract.RootElement.GetProperty("typescript").GetString());
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var endpoint = schema.RootElement.GetProperty("endpoints")[0];
        foreach (var direction in new[] { "request", "result" })
        {
            var shape = endpoint.GetProperty(direction);
            Assert.Equal("string", shape.GetProperty("type").GetString());
            if (format is not null) Assert.Equal(format, shape.GetProperty("format").GetString());
            else { Assert.Equal(1, shape.GetProperty("minLength").GetInt32()); Assert.Equal(1, shape.GetProperty("maxLength").GetInt32()); }
        }
        var source = result.Sources.Single(item => item.Contains("class DesktopEndpoints", StringComparison.Ordinal));
        Assert.DoesNotContain("JsonSerializer.Deserialize", source);
        Assert.DoesNotContain("JsonSerializer.Serialize", source);
        Assert.Contains(kind == "char" ? "char.IsSurrogate" : kind == "Uri" ? "Uri.TryCreate" : kind + ".TryParseExact", source);
    }

    [Theory]
    [InlineData("List")]
    [InlineData("IList")]
    [InlineData("IReadOnlyList")]
    [InlineData("IEnumerable")]
    [InlineData("ICollection")]
    [InlineData("IReadOnlyCollection")]
    [InlineData("HashSet")]
    public void ExactBaselineStandardCollectionsMaterializeStatically(string definition)
    {
        var result = Run("using System; using System.Collections.Generic; using NetWiv.Desktop; static class C { [DesktopEndpoint(\"x\")] internal static " + definition + "<DateOnly?> Echo(" + definition + "<DateOnly?> value) => value; }");
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        Assert.Contains("ReadonlyArray<string | null>", contract.RootElement.GetProperty("typescript").GetString());
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var endpoint = schema.RootElement.GetProperty("endpoints")[0];
        Assert.Equal("array", endpoint.GetProperty("request").GetProperty("type").GetString());
        Assert.False(endpoint.GetProperty("request").TryGetProperty("uniqueItems", out _));
        Assert.False(endpoint.GetProperty("result").TryGetProperty("uniqueItems", out _));
        Assert.Contains(result.Sources, source => source.Contains(definition == "HashSet" ? "new global::System.Collections.Generic.HashSet<" : "new global::System.Collections.Generic.List<", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Queue<int>")]
    [InlineData("SortedSet<int>")]
    [InlineData("System.Collections.IList")]
    [InlineData("Dictionary<double,string>")]
    public void CollectionsOutsideThePinnedMappingAreNotInferred(string type)
    {
        var result = Run("using System; using System.Collections.Generic; using NetWiv.Desktop; static class C { [DesktopEndpoint(\"x\")] internal static " + type + " Echo(" + type + " value) => value; }");
        Assert.Contains(result.Diagnostics, item => item.Id == "NWD003");
    }
}
