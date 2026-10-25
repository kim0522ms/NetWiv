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
    public void ExplicitNumericFlagsHaveDirectionalContractAndCachedClosedMetadata(int flags)
    {
        var result = Run(ContextBase + "[JsonSourceGenerationOptions(NumberHandling=(JsonNumberHandling)" + flags + ")] sealed class Context : StaticContext {}" + """
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static double Echo(double value) => value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        var types = contract.RootElement.GetProperty("typescript").GetString()!;
        var input = (flags & 1) != 0 ? "number | string" : (flags & 4) != 0 ? "number | \"NaN\" | \"Infinity\" | \"-Infinity\"" : "number";
        var output = (flags & 2) != 0 ? "string" : (flags & 4) != 0 ? "number | \"NaN\" | \"Infinity\" | \"-Infinity\"" : "number";
        Assert.Contains("defineEndpoint<" + input + ", " + output + ">", types);
        var source = result.Sources.Single(item => item.Contains("class DesktopEndpoints", StringComparison.Ordinal));
        Assert.Contains("DoubleConverter", source); Assert.Contains("ScalarInfo_", source);
        Assert.DoesNotContain("DefaultJsonTypeInfoResolver", source);
        Assert.DoesNotContain("GetTypeInfo(typeof", source);
    }

    [Fact]
    public void UnsetStrictAndConflictingMembersUseDistinctBoundedNodes()
    {
        var result = Run(ContextBase + """
            [JsonSourceGenerationOptions(NumberHandling=JsonNumberHandling.Strict)] sealed class Strict : StaticContext {}
            sealed class Dto {
                public long Exact {get;set;}
                [JsonNumberHandling(JsonNumberHandling.Strict)] public long Number {get;set;}
                [JsonNumberHandling(JsonNumberHandling.WriteAsString)] public int Text {get;set;}
                public int Plain {get;set;}
            }
            static class C {
                [DesktopEndpoint("owned")] internal static Dto A(Dto value) => value;
                [DesktopEndpoint("strict",JsonContext=typeof(Strict))] internal static long B(long value) => value;
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        var types = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains("\"exact\"?: DecimalString", types);
        Assert.Contains("\"number\"?: number", types);
        Assert.Contains("\"text\": string", types);
        Assert.Contains("\"plain\": number", types);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        Assert.Equal("integer", schema.RootElement.GetProperty("endpoints").EnumerateArray().Single(item=>item.GetProperty("id").GetString()=="strict").GetProperty("result").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(true)][InlineData(false)]
    public void ExplicitEnumsUseClosedConverterAndDescribeIntegerFallback(bool strings)
    {
        var result = Run(ContextBase + "[JsonSourceGenerationOptions(UseStringEnumConverter=" + (strings ? "true" : "false") + ")] sealed class Context : StaticContext {}" + """
            enum Mode { First=1, Alias=1, Last=2 }
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static Mode Echo(Mode value) => value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        var types = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains(strings ? "defineEndpoint<string | number, \"First\" | \"Alias\" | \"Last\" | number>" : "defineEndpoint<number, number>", types);
        Assert.Contains(result.Sources, source => source.Contains(strings ? "JsonStringEnumConverter<" : "GetEnumConverter<", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[JsonNumberHandling((JsonNumberHandling)8)] public int Value {get;set;}")]
    [InlineData("[JsonNumberHandling(JsonNumberHandling.WriteAsString)] public byte[] Value {get;set;} = new byte[0];")]
    [InlineData("[JsonNumberHandling(JsonNumberHandling.Strict)] public string Value {get;set;} = \"\";")]
    [InlineData("[JsonNumberHandling(JsonNumberHandling.WriteAsString)] public List<List<int>> Value {get;set;} = new();")]
    [InlineData("[JsonConverter(typeof(JsonStringEnumConverter<DayOfWeek>))] public int Value {get;set;}")]
    [InlineData("[JsonExtensionData,JsonNumberHandling(JsonNumberHandling.Strict)] public Dictionary<string,JsonElement> Value {get;set;} = new();")]
    [InlineData("[JsonExtensionData,JsonConverter(typeof(JsonStringEnumConverter<DayOfWeek>))] public Dictionary<string,JsonElement> Value {get;set;} = new();")]
    public void UnsupportedMemberPoliciesAreDiagnosedRatherThanSilentlyIgnored(string members)
    {
        var result = Run(ContextBase + " sealed class Dto { " + members.Replace("List<", "System.Collections.Generic.List<").Replace("Dictionary<", "System.Collections.Generic.Dictionary<") +
            " } static class C { [DesktopEndpoint(\"x\")] internal static Dto Echo(Dto value) => value; }");
        Assert.Contains(result.Diagnostics, item => item.Id == "NWD003");
    }
    [Theory]
    [InlineData("General")][InlineData("Web")][InlineData("(JsonSerializerDefaults)2")]
    public void NamedPresetsAreDiagnosedInsteadOfSilentlyDroppingImplicitReadSemantics(string preset)
    {
        var argument = preset.StartsWith("(", StringComparison.Ordinal) ? preset : "JsonSerializerDefaults." + preset;
        var result=Run(ContextBase + """
            namespace System.Text.Json.Serialization {
                [AttributeUsage(AttributeTargets.Class)] sealed class JsonSourceGenerationOptionsAttribute : Attribute {
                    public JsonSourceGenerationOptionsAttribute(JsonSerializerDefaults defaults) { }
                }
            }
            """ + "[JsonSourceGenerationOptions(" + argument + ")] sealed class Context : StaticContext {}" + """
            static class C { [DesktopEndpoint("x",JsonContext=typeof(Context))] internal static int Echo(int value)=>value; }
            """);
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003");
        Assert.DoesNotContain(result.Sources,source=>source.Contains("netwiv-desktop-contract-v1",StringComparison.Ordinal));
    }

    [Fact]
    public void SourceLookalikeEnumNameAttributeCannotPromiseUnsupportedRuntimeRenaming()
    {
        var result=Run("""
            using System; using NetWiv.Desktop; using System.Text.Json.Serialization;
            namespace System.Text.Json.Serialization {
                [AttributeUsage(AttributeTargets.Field)] sealed class JsonStringEnumMemberNameAttribute(string name) : Attribute { public string Name {get;}=name; }
            }
            enum Mode { [JsonStringEnumMemberName("wire-name")] First=1 }
            static class C { [DesktopEndpoint("x")] internal static Mode Echo(Mode value)=>value; }
            """);
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003");
        Assert.DoesNotContain(result.Sources,source=>source.Contains("netwiv-desktop-contract-v1",StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Mode[]", "ReadonlyArray<string | number>", "ReadonlyArray<\"A\" | \"B\" | number>")]
    [InlineData("System.Collections.Generic.List<Mode>", "ReadonlyArray<string | number>", "ReadonlyArray<\"A\" | \"B\" | number>")]
    [InlineData("System.Collections.Generic.List<Mode?>", "ReadonlyArray<string | number | null>", "ReadonlyArray<\"A\" | \"B\" | number | null>")]
    [InlineData("System.Collections.Generic.Dictionary<string,Mode>", "Readonly<Record<string, string | number>>", "Readonly<Record<string, \"A\" | \"B\" | number>>")]
    public void ContextEnumFallbackInContainersCannotOverrideTheElementConverter(string type,string input,string output)
    {
        var result=Run(ContextBase + """
            [JsonSourceGenerationOptions(UseStringEnumConverter=false)] sealed class Context : StaticContext { }
            [JsonConverter(typeof(JsonStringEnumConverter<Mode>))] enum Mode { A=1, B=2 }
            """ + "static class C { [DesktopEndpoint(\"x\",JsonContext=typeof(Context))] internal static " + type + " Echo(" + type + " value)=>value; }");
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item=>item.Severity==DiagnosticSeverity.Error);
        using var contract=Contract(result);
        Assert.Contains("defineEndpoint<"+input+", "+output+">",contract.RootElement.GetProperty("typescript").GetString());
        using var schema=JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        Assert.Contains("\"enum\":[\"A\",\"B\"]",schema.RootElement.GetProperty("endpoints")[0].GetProperty("result").GetRawText());
    }

}
