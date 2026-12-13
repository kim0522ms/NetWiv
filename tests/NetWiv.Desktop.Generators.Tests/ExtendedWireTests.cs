using System.Text.Json;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Fact]
    public void NestedDiscriminatorsAndDeclaredConvertersUseTheSameWireShape()
    {
        var result = Run("""
            using NetWiv.Desktop;
            using System.Text.Json.Serialization;
            [DesktopWireConverter(typeof(string), typeof(Codes))]
            public readonly record struct Code(string Text);
            public static class Codes
            {
                public static Code FromWire(string value) => new(value);
                public static string ToWire(Code value) => value.Text;
            }
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind"), JsonDerivedType(typeof(Bird), "bird")]
            public abstract record Animal;
            [JsonPolymorphic(TypeDiscriminatorPropertyName = "species"), JsonDerivedType(typeof(Sparrow), 3)]
            public abstract record Bird : Animal;
            public sealed record Sparrow(Code Code, object Data) : Bird;
            public static class C { [DesktopEndpoint("x")] public static Animal Echo(Animal value) => value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        var ts = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains("\"kind\": \"bird\"; \"species\": 3", ts);
        Assert.Contains("\"data\": unknown", ts);
        Assert.Contains("\"code\": string", ts);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var variants = schema.RootElement.GetProperty("definitions").EnumerateObject().Select(item => item.Value)
            .Where(item => item.TryGetProperty("oneOf", out _)).ToArray();
        Assert.Equal(2, variants.Length);
        foreach (var union in variants)
        {
            var branch = union.GetProperty("oneOf")[0];
            var properties = branch.GetProperty("properties");
            Assert.Equal("bird", properties.GetProperty("kind").GetProperty("const").GetString());
            Assert.Equal(3, properties.GetProperty("species").GetProperty("const").GetInt32());
            Assert.Equal("string", properties.GetProperty("code").GetProperty("type").GetString());
            Assert.Equal("{}", properties.GetProperty("data").GetRawText());
            Assert.Equal(4, branch.GetProperty("required").GetArrayLength());
        }
    }

    [Theory]
    [InlineData("[DesktopWireConverter(typeof(string), typeof(Dto))] public sealed class Dto {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Child), 1)] public abstract class Dto {} [JsonPolymorphic, JsonDerivedType(typeof(Leaf), 2)] public abstract class Child : Dto {} public sealed class Leaf : Child {}")]
    public void RejectsAmbiguousWireContracts(string declaration)
    {
        var result = Run("using NetWiv.Desktop; using System.Text.Json.Serialization; " + declaration +
            " static class C { [DesktopEndpoint(\"x\")] internal static Dto Echo(Dto value) => value; }");
        Assert.Contains(result.Diagnostics, item => item.Id == "NWD003");
    }
}
