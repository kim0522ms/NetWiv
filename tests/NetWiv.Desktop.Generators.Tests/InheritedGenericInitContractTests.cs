using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Fact]
    public void PartialNonGenericDerivedUsesTaggedConstructionForGenericBaseInit()
    {
        var result=Run(ContextBase+"""
            [JsonSourceGenerationOptions(NumberHandling=JsonNumberHandling.Strict)] sealed class First : StaticContext {}
            [JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase)] sealed class Second : StaticContext {}
            public class Base<T> { public T Value {get;init;}=default!; public string Label {get;init;}="seed"; }
            public sealed partial class Dto : Base<long> { public int Own {get;init;}=7; }
            static class C {
                [DesktopEndpoint("first",JsonContext=typeof(First))] internal static Dto A(Dto value)=>value;
                [DesktopEndpoint("second",JsonContext=typeof(Second))] internal static Dto B(Dto value)=>value;
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        var constructors=result.Sources.Single(source=>source.Contains("partial class @Dto",StringComparison.Ordinal));
        Assert.DoesNotContain("@Dto<",constructors);
        Assert.Equal(1,constructors.Split("public @Dto()").Length-1);
        Assert.Equal(2,constructors.Split(") : this()").Length-1);
        Assert.Contains("long value_",constructors);
        Assert.Contains("if (has_",constructors);
        Assert.DoesNotContain(result.Sources,source=>source.Contains("extern void Set_",StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("public sealed class Dto : Base<int> {}","Dto")]
    [InlineData("public static class Outer { public sealed partial class Dto : Base<int> {} }","Outer.Dto")]
    public void UnsupportedDerivedGenericInitConstructionRetainsDiagnostic(string declaration,string type)
    {
        var result=Run("using NetWiv.Desktop; public class Base<T> { public T Value {get;init;} } "+declaration+
            " static class C { [DesktopEndpoint(\"x\")] internal static "+type+" Echo("+type+" value)=>value; }");
        Assert.Contains(result.Diagnostics,item=>item.Id=="NWD003" && item.GetMessage().Contains("source top-level partial class",StringComparison.Ordinal));
        Assert.DoesNotContain(result.Sources,source=>source.Contains("netwiv-desktop-contract-v1",StringComparison.Ordinal));
    }

    [Fact]
    public void ConstructorBoundGenericBaseInitDoesNotRequireDerivedPartial()
    {
        var result=Run("""
            using NetWiv.Desktop;
            public class Base<T> { public T Value {get;init;} }
            public sealed class Dto : Base<int> { public Dto(int value) { Value=value; } }
            static class C { [DesktopEndpoint("x")] internal static Dto Echo(Dto value)=>value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(),item=>item.Severity==DiagnosticSeverity.Error);
        Assert.DoesNotContain(result.Sources,source=>source.Contains("partial class @Dto",StringComparison.Ordinal));
        Assert.DoesNotContain(result.Sources,source=>source.Contains("extern void Set_",StringComparison.Ordinal));
    }
}
