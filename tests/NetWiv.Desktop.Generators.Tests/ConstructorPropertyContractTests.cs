using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Theory]
    [InlineData("public int Constructor {get;set;}", "Dto Echo(Dto value)=>value")]
    [InlineData("[JsonPropertyName(\"constructor\")] public int Other {get;set;}", "Dto Echo(Dto value)=>value")]
    [InlineData("[JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int Constructor {get;set;}", "Dto Echo(int value)=>new()")]
    public void OptionalTypedConstructorWirePropertyHasActionableDiagnostic(string member,string endpoint)
    {
        var result=Run(ContextBase+"public sealed class Dto { "+member+" } static class C { [DesktopEndpoint(\"x\")] internal static "+endpoint+"; }");
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("optional typed JSON property 'constructor'",StringComparison.Ordinal));
        Assert.DoesNotContain(result.Sources,source=>source.Contains("netwiv-desktop-contract-v1",StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[JsonRequired] public int Constructor {get;set;}", "Dto Echo(Dto value)=>value")]
    [InlineData("public int Constructor => 7;", "Dto Echo(Dto value)=>value")]
    [InlineData("[JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Constructor {get;set;}", "Dto Echo(Dto value)=>value")]
    [InlineData("public int Constructor {get;set;}", "Dto Echo(int value)=>new()")]
    [InlineData("[JsonRequired,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int Constructor {get;set;}", "int Echo(Dto value)=>0")]
    public void RequiredUnknownAndInactiveConstructorDirectionsRemainLegal(string member,string endpoint)
    {
        var result=Run(ContextBase+"public sealed class Dto { "+member+" } static class C { [DesktopEndpoint(\"constructor\")] internal static "+endpoint+"; }");
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
    }

    [Fact]
    public void ExactWireNameAndCaseInsensitiveOptionalDeclarationDetermineBoundary()
    {
        var exact=Run(ContextBase+"[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.Unspecified)] sealed class Exact : StaticContext {} public sealed class Dto { public int Constructor {get;set;} } static class C { [DesktopEndpoint(\"x\",JsonContext=typeof(Exact))] internal static Dto Echo(Dto value)=>value; }");
        Assert.Empty(exact.Diagnostics);
        Assert.DoesNotContain(exact.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        var insensitive=Run(PresetContext("JsonSerializerDefaults.Web,GenerationMode=JsonSourceGenerationMode.Metadata")+"public sealed class Dto { [JsonRequired] public int Constructor {get;set;} } static class C { [DesktopEndpoint(\"x\",JsonContext=typeof(Context))] internal static Dto Echo(Dto value)=>value; }");
        Assert.Contains(insensitive.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("optional typed JSON property 'constructor'",StringComparison.Ordinal));
    }
}
