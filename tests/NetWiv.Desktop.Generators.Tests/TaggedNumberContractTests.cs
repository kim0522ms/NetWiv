using System;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Theory]
    [InlineData(0)][InlineData(1)][InlineData(2)][InlineData(3)]
    [InlineData(4)][InlineData(5)][InlineData(6)][InlineData(7)]
    public void TaggedRootNumberPoliciesRemainLocalRatherThanOverrideVariantPolicies(int flags)
    {
        var result=Run(ContextBase+"""
            [JsonSourceGenerationOptions(NumberHandling=JsonNumberHandling.Strict,PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase)] sealed class Context : StaticContext {}
            [JsonPolymorphic(TypeDiscriminatorPropertyName="kind")]
            [JsonDerivedType(typeof(Plain),"plain"),JsonDerivedType(typeof(Numeric),"numeric")]
            """+"[JsonNumberHandling((JsonNumberHandling)"+flags+")]"+"""
            abstract class Root {
                public int Inherited {get;set;}
                [JsonNumberHandling(JsonNumberHandling.Strict)] public int StrictMember {get;set;}
                [JsonNumberHandling(JsonNumberHandling.WriteAsString)] public int StringMember {get;set;}
            }
            sealed class Plain : Root { public long Value {get;set;} }
            [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString|JsonNumberHandling.WriteAsString)]
            sealed class Numeric : Root { public long Value {get;set;} }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Root Echo(Root value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        using var contract=Contract(result);
        using var schema=JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        JsonElement Branch(string direction,string tag) {
            var reference=schema.RootElement.GetProperty("endpoints")[0].GetProperty(direction).GetProperty("$ref").GetString()!.Split('/').Last();
            return schema.RootElement.GetProperty("definitions").GetProperty(reference).GetProperty("oneOf").EnumerateArray()
                .Single(branch=>branch.GetProperty("properties").GetProperty("kind").GetProperty("const").GetString()==tag).GetProperty("properties");
        }
        var plain=Branch("result","plain"); var numeric=Branch("result","numeric");
        foreach(var name in new[]{"inherited","strictMember","value"}) Assert.Equal("integer",plain.GetProperty(name).GetProperty("type").GetString());
        Assert.Equal("string",plain.GetProperty("stringMember").GetProperty("type").GetString());
        foreach(var name in new[]{"inherited","value","stringMember"}) Assert.Equal("string",numeric.GetProperty(name).GetProperty("type").GetString());
        Assert.Equal("integer",numeric.GetProperty("strictMember").GetProperty("type").GetString());
        Assert.Equal("integer",Branch("request","plain").GetProperty("inherited").GetProperty("type").GetString());
        Assert.True(Branch("request","numeric").GetProperty("inherited").TryGetProperty("anyOf",out _));
    }

    [Fact]
    public void TaggedRootNumberAnnotationDoesNotReplaceIndependentUnsetLongEncoding()
    {
        var result=Run("""
            using NetWiv.Desktop; using System.Text.Json.Serialization;
            [JsonPolymorphic,JsonDerivedType(typeof(Leaf),"leaf"),JsonNumberHandling(JsonNumberHandling.WriteAsString)]
            abstract class Root {}
            sealed class Leaf : Root { public long Value {get;set;} }
            static class C { [DesktopEndpoint("x")] internal static Root Echo(Root value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
        using var contract=Contract(result);
        Assert.Contains("\"value\": DecimalString",contract.RootElement.GetProperty("typescript").GetString());
    }
}
