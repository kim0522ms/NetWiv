using System;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    private const string ContextBase = """
        #nullable enable
        using System; using System.Text.Json; using System.Text.Json.Serialization; using System.Text.Json.Serialization.Metadata;
        using NetWiv.Desktop;
        abstract class StaticContext : JsonSerializerContext {
          protected StaticContext() : base(null) { }
          protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
          public override JsonTypeInfo? GetTypeInfo(Type type) => null;
        }
        """;

    [Fact]
    public void SameDtoUsesExplicitContextNamesFieldPoliciesAndDirectionalDeclarations()
    {
        var result = Run(ContextBase + """
            [JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase, IncludeFields=true, DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull)]
            sealed class Camel : StaticContext { }
            [JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingDefault)]
            sealed class Snake : StaticContext { }
            public sealed class Dto {
                public string? URLValue {get;init;} = "seed";
                public int Field;
                [JsonIgnore(Condition=JsonIgnoreCondition.Never)] public int Always {get;set;}
                public int Computed => Always + 1;
            }
            static class C {
                [DesktopEndpoint("camel",JsonContext=typeof(Camel))] internal static Dto Camel(Dto value) => value;
                [DesktopEndpoint("snake",JsonContext=typeof(Snake))] internal static Dto Snake(Dto value) => value;
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var endpoints = schema.RootElement.GetProperty("endpoints");
        var definitions = schema.RootElement.GetProperty("definitions");
        JsonElement Shape(string id, string direction) => definitions.GetProperty(endpoints.EnumerateArray().Single(item => item.GetProperty("id").GetString() == id)
            .GetProperty(direction).GetProperty("$ref").GetString()!.Split('/').Last());
        Assert.True(Shape("camel", "request").GetProperty("properties").TryGetProperty("field", out _));
        Assert.False(Shape("snake", "request").GetProperty("properties").TryGetProperty("field", out _));
        Assert.True(Shape("camel", "result").GetProperty("properties").TryGetProperty("urlValue", out _));
        Assert.True(Shape("snake", "result").GetProperty("properties").TryGetProperty("url_value", out _));
        Assert.Empty(Shape("camel", "request").GetProperty("required").EnumerateArray());
        Assert.DoesNotContain(Shape("camel", "result").GetProperty("required").EnumerateArray(), property => property.GetString() == "urlValue");
        Assert.Contains(Shape("snake", "result").GetProperty("required").EnumerateArray(), property => property.GetString() == "always");
        var types = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains("Input {", types); Assert.Contains("Output {", types);
        Assert.Contains("\"computed\"?: unknown", types);
        Assert.Contains("\"computed\": number", types);
    }

    [Theory]
    [InlineData("None", "URLValue")]
    [InlineData("CamelCase", "urlValue")]
    [InlineData("SnakeCaseLower", "url_value")]
    [InlineData("SnakeCaseUpper", "URL_VALUE")]
    [InlineData("KebabCaseLower", "url-value")]
    [InlineData("KebabCaseUpper", "URL-VALUE")]
    public void ExplicitBuiltInContextNamingIsNotInferredFromOtherContexts(string policy, string expected)
    {
        var result = Run(ContextBase + "[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy." + policy + ")] sealed class Context : StaticContext {}" + """
            sealed record Dto(string URLValue);
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto request) => request; }
            """);
        Assert.Empty(result.Diagnostics);
        using var contract = Contract(result);
        Assert.Contains("\"" + expected + "\": string", contract.RootElement.GetProperty("typescript").GetString());
    }

    [Theory]
    [InlineData("DefaultIgnoreCondition=JsonIgnoreCondition.Always")]
    [InlineData("DefaultIgnoreCondition=(JsonIgnoreCondition)4")]
    [InlineData("PropertyNameCaseInsensitive=true")]
    public void UnsupportedContextPoliciesDoNotPublishAnAssumedContract(string setting)
    {
        var result = Run(ContextBase + "[JsonSourceGenerationOptions(" + setting + ")] sealed class Context : StaticContext {}" + """
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static int Echo(int request) => request; }
            """);
        Assert.Contains(result.Diagnostics, item => item.Id == "NWD003");
        Assert.DoesNotContain(result.Sources, source => source.Contains("netwiv-desktop-contract-v1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Dictionary", "{get;set;} = new();")]
    [InlineData("IDictionary", "{get;init;} = new Dictionary<string,JsonElement>();")]
    public void RestrictedExtensionDataKeepsKnownMemberTypesAndFlattensUnknownJson(string dictionary, string accessors)
    {
        var result = Run("using NetWiv.Desktop; using System.Text.Json; using System.Text.Json.Serialization; using System.Collections.Generic; public sealed class Dto { public required string Name {get;set;} [JsonExtensionData] public " +
            dictionary + "<string,JsonElement> Extra " + accessors + " } public static class C { [DesktopEndpoint(\"x\")] public static Dto Echo(Dto request) => request; }");
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        var types = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Equal(2, types.Split("[key: string]: unknown;").Length - 1);
        Assert.DoesNotContain("\"extra\"", types);
        Assert.Contains("\"name\": string", types);
    }

    [Theory]
    [InlineData("[JsonExtensionData] public Dictionary<string,object> Extra {get;set;} = new();")]
    [InlineData("[JsonExtensionData] public required Dictionary<string,JsonElement> Extra {get;set;}")]
    [InlineData("[JsonExtensionData] public Dictionary<string,JsonElement> Extra {private get;set;} = new();")]
    [InlineData("[JsonExtensionData] public Dictionary<string,JsonElement> Extra {set { }}")]
    [InlineData("[JsonExtensionData] public Dictionary<string,JsonElement> Extra {get;set;} = new(); [JsonExtensionData] public Dictionary<string,JsonElement> Other {get;set;} = new();")]
    [InlineData("[JsonIgnore(Condition=(JsonIgnoreCondition)5)] public int Value {get;set;}")]
    public void InvalidExtensionAndUnavailableModernConditionsAreDiagnosed(string members)
    {
        var result = Run("using NetWiv.Desktop; using System.Text.Json; using System.Text.Json.Serialization; using System.Collections.Generic; public sealed class Dto { " + members +
            " } public static class C { [DesktopEndpoint(\"x\")] public static Dto Echo(Dto request) => request; }");
        Assert.Contains(result.Diagnostics, item => item.Id == "NWD003");
    }
    [Fact]
    public void PartialGenericInitConstructionPreservesConstraintsAndImplicitDefaultConstructor()
    {
        var result = Run(ContextBase + """
            [JsonSourceGenerationOptions(IncludeFields=true)] sealed class First : StaticContext { }
            [JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase)] sealed class Second : StaticContext { }
            public sealed partial class Dto<T> where T : struct {
                public T Value {get;init;} = default;
                public string Label {get;init;} = "initial";
            }
            static class C {
                [DesktopEndpoint("first",JsonContext=typeof(First))] internal static Dto<long> A(Dto<long> request) => request;
                [DesktopEndpoint("second",JsonContext=typeof(Second))] internal static Dto<int> B(Dto<int> request) => request;
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        var constructors = result.Sources.Single(source => source.Contains("partial class @Dto", StringComparison.Ordinal));
        Assert.Equal(1, constructors.Split("public @Dto()").Length - 1);
        Assert.Equal(2, constructors.Split(") : this()").Length - 1);
        Assert.Contains("T value_", constructors);
        Assert.DoesNotContain(result.Sources, source => source.Contains("extern void Set_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("public sealed class Dto<T> { public T Value {get;init;} }")]
    [InlineData("public static class Outer { public sealed partial class Dto<T> { public T Value {get;init;} } }")]
    public void GenericInitWithoutPartialUsesObjectInitializers(string declaration)
    {
        var type = declaration.Contains("Outer", StringComparison.Ordinal) ? "Outer.Dto<int>" : "Dto<int>";
        var result = Run("using NetWiv.Desktop; " + declaration + " static class C { [DesktopEndpoint(\"x\")] internal static " + type + " Echo(" + type + " value) => value; }");
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Sources, source => source.Contains("@Value = p_Value", StringComparison.Ordinal));
    }

    [Fact]
    public void InheritedInitUsesItsActualDeclaringTypeAndGenericBaseInitializer()
    {
        var result = Run("""
            using NetWiv.Desktop;
            public class Base { public string Label {get;init;} = "seed"; }
            public sealed class Dto : Base { }
            static class C { [DesktopEndpoint("x")] internal static Dto Echo(Dto request) => request; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Sources, source => source.Contains("global::Base target, string value", StringComparison.Ordinal));
        var generic = Run("""
            using NetWiv.Desktop;
            public class Base<T> { public T Value {get;init;} }
            public sealed class Dto : Base<int> { }
            static class C { [DesktopEndpoint("x")] internal static Dto Echo(Dto request) => request; }
            """);
        Assert.Empty(generic.Diagnostics);
        Assert.DoesNotContain(generic.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
    }

}
