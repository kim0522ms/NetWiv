using System;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    // Generator-driver units check emitted source/diagnostics; actual source-generated
    // metadata and dispatch are exercised in both executable oracle consumers.
    private static string PresetContext(string options, string roots = "[JsonSerializable(typeof(Dto))]") => """
        #nullable enable
        using System; using System.Text.Json; using System.Text.Json.Serialization; using System.Text.Json.Serialization.Metadata;
        using NetWiv.Desktop;
        """ + "[JsonSourceGenerationOptions(" + options + ")]" + roots + """
        partial class Context : JsonSerializerContext {
            public static Context Default {get;} = new();
            public Context() : base(null) {}
            protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
            public override JsonTypeInfo? GetTypeInfo(Type type) => null;
        }
        """;

    [Theory]
    [InlineData("Skip", true)]
    [InlineData("Disallow", false)]
    public void ExplicitUnmappedHandlingWithoutPresetControlsInputOnly(string handling, bool open)
    {
        var result = Run(PresetContext("GenerationMode=JsonSourceGenerationMode.Metadata,UnmappedMemberHandling=JsonUnmappedMemberHandling." + handling) + """
            sealed class Dto { public int Value {get;set;} }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
        using var contract = Contract(result);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var definitions = schema.RootElement.GetProperty("definitions");
        Assert.Equal(open ? JsonValueKind.Object : JsonValueKind.False, definitions.GetProperty("Dto0Input").GetProperty("additionalProperties").ValueKind);
        Assert.False(definitions.GetProperty("Dto0Output").GetProperty("additionalProperties").GetBoolean());
    }

    [Theory]
    [InlineData("General",false)]
    [InlineData("Web",true)]
    public void NamedPresetsUseSelectedStaticMetadataAndTruthfulDirectionalShapes(string preset,bool web)
    {
        var result=Run(PresetContext("JsonSerializerDefaults."+preset+",GenerationMode=JsonSourceGenerationMode.Metadata")+"""
            enum Mode { First=1 }
            sealed class Dto {
                public Dto(int count,string text) { Count=count; Text=text; }
                public int Count {get;}
                public string Text {get;}
                public long Exact {get;set;}
                public decimal Price {get;set;}
                public Mode State {get;set;}
                public byte[] Data {get;set;}=[];
                public string[] Values {get;set;}=[];
            }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        var source=result.Sources.Single(item=>item.Contains("class DesktopEndpoints",StringComparison.Ordinal));
        Assert.Contains("IJsonTypeInfoResolver)global::Context.Default).GetTypeInfo(typeof(global::Dto), global::Context.Default.Options)",source);
        Assert.DoesNotContain("new Codec_",source);
        Assert.DoesNotContain("DefaultJsonTypeInfoResolver",source);
        using var contract=Contract(result);
        var ts=contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains("[key: string]: unknown",ts);
        Assert.Contains("defineEndpoint<Dto0Input | null, Dto0Output | null>",ts);
        using var schema=JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var input=schema.RootElement.GetProperty("definitions").GetProperty("Dto0Input");
        var output=schema.RootElement.GetProperty("definitions").GetProperty("Dto0Output").GetProperty("properties");
        Assert.Empty(input.GetProperty("required").EnumerateArray());
        var exact=web?"exact":"Exact";
        Assert.Equal("integer",output.GetProperty(exact).GetProperty("type").GetString());
        Assert.Equal("number",output.GetProperty(web?"price":"Price").GetProperty("type").GetString());
        Assert.Equal("integer",output.GetProperty(web?"state":"State").GetProperty("type").GetString());
        Assert.Equal("base64",output.GetProperty(web?"data":"Data").GetProperty("anyOf")[0].GetProperty("contentEncoding").GetString());
        Assert.Equal(web,input.TryGetProperty("x-netwiv-propertyNameComparison",out _));
    }

    [Theory]
    [InlineData("JsonSerializerDefaults.General")]
    [InlineData("JsonSerializerDefaults.Web,GenerationMode=JsonSourceGenerationMode.Serialization")]
    public void PresetsRequireExplicitMetadata(string options)
    {
        var result=Run(PresetContext(options)+"sealed class Dto {} static class C { [DesktopEndpoint(\"x\",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }");
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("GenerationMode = JsonSourceGenerationMode.Metadata",StringComparison.Ordinal));
        Assert.DoesNotContain(result.Sources,source=>source.Contains("netwiv-desktop-contract-v1",StringComparison.Ordinal));
    }

    [Fact]
    public void PresetRootsMustBeExplicitRatherThanRelyOnRuntimeDiscovery()
    {
        var result=Run(PresetContext("JsonSerializerDefaults.General,GenerationMode=JsonSourceGenerationMode.Metadata","[JsonSerializable(typeof(int))]")+"""
            sealed class Dto { public int Value {get;set;} }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("ExactEndpointRoot",StringComparison.Ordinal));
    }

    [Fact]
    public void WebMemberCollisionsUseOrdinalIgnoreCase()
    {
        var result=Run(PresetContext("JsonSerializerDefaults.Web,GenerationMode=JsonSourceGenerationMode.Metadata")+"""
            sealed class Dto { [JsonPropertyName("value")] public int A {get;set;} [JsonPropertyName("VALUE")] public int B {get;set;} }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("unique",StringComparison.Ordinal));
    }

    [Fact]
    public void PresetExplicitOverridesReplaceDefaultsInTheWholeContract()
    {
        var result=Run(PresetContext("JsonSerializerDefaults.Web,GenerationMode=JsonSourceGenerationMode.Metadata,PropertyNameCaseInsensitive=false,PropertyNamingPolicy=JsonKnownNamingPolicy.Unspecified,NumberHandling=JsonNumberHandling.WriteAsString,UseStringEnumConverter=true,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow")+"""
            enum Mode { First=1 }
            sealed class Dto { public long Exact {get;set;} public Mode State {get;set;} }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
        using var contract=Contract(result);
        using var schema=JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var input=schema.RootElement.GetProperty("definitions").GetProperty("Dto0Input");
        var output=schema.RootElement.GetProperty("definitions").GetProperty("Dto0Output").GetProperty("properties");
        Assert.False(input.GetProperty("additionalProperties").GetBoolean());
        Assert.False(input.TryGetProperty("x-netwiv-propertyNameComparison",out _));
        Assert.Equal("string",output.GetProperty("Exact").GetProperty("type").GetString());
        Assert.Equal("First",output.GetProperty("State").GetProperty("anyOf")[0].GetProperty("enum")[0].GetString());
    }

    [Theory]
    [InlineData("[System.Diagnostics.CodeAnalysis.AllowNull] public string Text {get;set;}=\"seed\";")]
    [InlineData("public string Text { [return: System.Diagnostics.CodeAnalysis.MaybeNull] get=>null; }")]
    [InlineData("public string Text {get; [param: System.Diagnostics.CodeAnalysis.AllowNull] set; }=\"seed\";")]
    [InlineData("public Dto([System.Diagnostics.CodeAnalysis.AllowNull] string text) { Text=text; } public string Text {get;}")]
    [InlineData("[JsonExtensionData] public System.Collections.Generic.Dictionary<string,JsonElement> Extra {get;}=new();")]
    [InlineData("[JsonExtensionData] public System.Collections.Generic.Dictionary<string,JsonElement> Extra {get;set;}=new();")]
    public void UnmappedPresetMemberSemanticsAreDiagnosed(string member)
    {
        var result=Run(PresetContext("JsonSerializerDefaults.General,GenerationMode=JsonSourceGenerationMode.Metadata")+"sealed class Dto { "+member+" } static class C { [DesktopEndpoint(\"x\",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }");
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003");
    }

    [Theory]
    [InlineData("JsonSourceGenerationMode.Default")]
    [InlineData("JsonSourceGenerationMode.Serialization")]
    public void PerTypePresetFastPathOverridesCannotBypassMetadataPolicy(string mode)
    {
        var result=Run(PresetContext("JsonSerializerDefaults.General,GenerationMode=JsonSourceGenerationMode.Metadata","[JsonSerializable(typeof(Dto),GenerationMode="+mode+")]")+"sealed class Dto {} static class C { [DesktopEndpoint(\"x\",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }");
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("per-type",StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void ContextDirectionsRequireTargetDeclaredEnumAndMetadata(int condition)
    {
        // Source-defined options emulate the newer attribute surface only for
        // static generator-driver coverage; executable JSON10 oracles prove its behavior.
        const string modernOptions="""
            namespace System.Text.Json.Serialization {
                enum ModernIgnore { Never=0, WhenWriting=4, WhenReading=5 }
                [AttributeUsage(AttributeTargets.Class)] sealed class JsonSourceGenerationOptionsAttribute : Attribute {
                    public ModernIgnore DefaultIgnoreCondition {get;set;}
                    public JsonSourceGenerationMode GenerationMode {get;set;}
                }
            }
            """;
        var source=ContextBase+modernOptions+"[JsonSourceGenerationOptions(DefaultIgnoreCondition=(ModernIgnore)"+condition+",GenerationMode=JsonSourceGenerationMode.Metadata)] sealed class Context : StaticContext {}"+"""
            sealed class Dto { public int Value {get;set;} public string? Text {get;set;} }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }
            """;
        var result=Run(source);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        using var contract=Contract(result);
        using var schema=JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        foreach(var name in new[]{"Dto0Input","Dto0Output"})
        {
            var properties=schema.RootElement.GetProperty("definitions").GetProperty(name).GetProperty("properties");
            Assert.True(properties.TryGetProperty("Value",out _));
            Assert.True(properties.TryGetProperty("Text",out _));
        }
        var missingMode=Run(source.Replace(",GenerationMode=JsonSourceGenerationMode.Metadata","",StringComparison.Ordinal));
        Assert.Contains(missingMode.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("directional ignore defaults require explicit",StringComparison.Ordinal));
    }
}
