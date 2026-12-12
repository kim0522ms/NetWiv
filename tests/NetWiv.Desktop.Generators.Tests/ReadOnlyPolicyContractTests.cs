using System;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Theory]
    [InlineData(false,false)][InlineData(false,true)][InlineData(true,false)][InlineData(true,true)]
    public void MetadataReadOnlyPoliciesAffectOutputButKeepConstructorInputAndOverrides(bool properties,bool fields)
    {
        var result=Run(ContextBase + "[JsonSourceGenerationOptions(GenerationMode=JsonSourceGenerationMode.Metadata,IncludeFields=true,IgnoreReadOnlyProperties="+(properties?"true":"false")+",IgnoreReadOnlyFields="+(fields?"true":"false")+")] sealed class Context : StaticContext {}" + """
            class Parent { public int Inherited => 1; }
            sealed class Dto : Parent {
                public Dto(int ctor) { Ctor=ctor; }
                public int Ctor {get;}
                public string Scalar => "text";
                public int PrivateSetter {get;private set;}
                public int Mutable {get;set;}
                public int Init {get;init;}
                public System.Collections.Generic.List<int> Items {get;}=new();
                public byte[] Bytes {get;}=new byte[0];
                public readonly int Field=3;
                public readonly System.Collections.Generic.List<int> FieldItems=new();
                [JsonIgnore(Condition=JsonIgnoreCondition.Never)] public int Always => 4;
                [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int Conditional => 5;
                [JsonIgnore(Condition=JsonIgnoreCondition.Never)] public readonly int AlwaysField=6;
            }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        using var contract=Contract(result);
        using var schema=JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var endpoint=schema.RootElement.GetProperty("endpoints")[0];
        JsonElement Shape(string direction)=>schema.RootElement.GetProperty("definitions").GetProperty(endpoint.GetProperty(direction).GetProperty("$ref").GetString()!.Split('/').Last());
        var input=Shape("request"); var output=Shape("result").GetProperty("properties");
        Assert.Contains(input.GetProperty("required").EnumerateArray(),item=>item.GetString()=="Ctor");
        foreach(var name in new[]{"Ctor","Scalar","PrivateSetter","Inherited","Bytes"}) Assert.Equal(!properties,output.TryGetProperty(name,out _));
        Assert.Equal(!fields,output.TryGetProperty("Field",out _));
        foreach(var name in new[]{"Mutable","Init","Items","FieldItems","Always","Conditional","AlwaysField"}) Assert.True(output.TryGetProperty(name,out _));
        Assert.True(input.GetProperty("properties").TryGetProperty("Scalar",out var ignored));
        Assert.Empty(ignored.EnumerateObject());
    }

    [Theory]
    [InlineData("")]
    [InlineData("GenerationMode=JsonSourceGenerationMode.Default,")]
    [InlineData("GenerationMode=JsonSourceGenerationMode.Serialization,")]
    public void EnabledReadOnlyPolicyRequiresExplicitMetadataRatherThanFastPathGuess(string mode)
    {
        var result=Run(ContextBase+"[JsonSourceGenerationOptions("+mode+"IgnoreReadOnlyProperties=true)] sealed class Context : StaticContext {}"+"""
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static int Echo(int value)=>value; }
            """);
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("GenerationMode = JsonSourceGenerationMode.Metadata",StringComparison.Ordinal));
        Assert.DoesNotContain(result.Sources,source=>source.Contains("netwiv-desktop-contract-v1",StringComparison.Ordinal));
    }

    [Fact]
    public void ExplicitFalseReadOnlyFlagsDoNotRequireMetadata()
    {
        var result=Run(ContextBase+"""
            [JsonSourceGenerationOptions(IgnoreReadOnlyProperties=false,IgnoreReadOnlyFields=false)] sealed class Context : StaticContext {}
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static int Echo(int value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void JsonIncludeReadOnlyScalarFieldHasActionableDiagnosticUnlessMemberConditionOverrides()
    {
        const string start=ContextBase+"[JsonSourceGenerationOptions(GenerationMode=JsonSourceGenerationMode.Metadata,IgnoreReadOnlyFields=true)] sealed class Context : StaticContext {}";
        const string end=" static class C { [DesktopEndpoint(\"x\",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }";
        var rejected=Run(start+"sealed class Dto { [JsonInclude] public readonly int Value=1; }"+end);
        Assert.Contains(rejected.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("IncludeFields = true",StringComparison.Ordinal));
        var allowed=Run(start+"sealed class Dto { [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.Never)] public readonly int Value=1; }"+end);
        Assert.Empty(allowed.Diagnostics);
        Assert.DoesNotContain(allowed.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
    }
    [Theory]
    [InlineData("JsonSourceGenerationMode.Default")]
    [InlineData("JsonSourceGenerationMode.Serialization")]
    [InlineData("JsonSourceGenerationMode.Metadata | JsonSourceGenerationMode.Serialization")]
    public void PerTypeFastPathOverridesCannotBypassMetadataContextRestriction(string mode)
    {
        var result=Run(ContextBase+"[JsonSourceGenerationOptions(GenerationMode=JsonSourceGenerationMode.Metadata,IgnoreReadOnlyProperties=true)] [JsonSerializable(typeof(Dto),GenerationMode="+mode+")] sealed class Context : StaticContext {}"+"""
            sealed class Dto { public int Value=>1; }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("per-type JsonSerializable GenerationMode",StringComparison.Ordinal));
        Assert.DoesNotContain(result.Sources,source=>source.Contains("netwiv-desktop-contract-v1",StringComparison.Ordinal));
    }

    [Fact]
    public void PerTypeMetadataPreservesTheMetadataContext()
    {
        var result=Run(ContextBase+"""
            [JsonSourceGenerationOptions(GenerationMode=JsonSourceGenerationMode.Metadata,IgnoreReadOnlyProperties=true)]
            [JsonSerializable(typeof(Dto),GenerationMode=JsonSourceGenerationMode.Metadata)] sealed class Context : StaticContext {}
            sealed class Dto { public int Value=>1; }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
    }

}
