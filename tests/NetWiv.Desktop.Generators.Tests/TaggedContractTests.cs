using System;
using System.Linq;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Fact]
    public void ClosedGenericDtosRetainSubstitutedMembersConstructorsAndRecursiveShapes()
    {
        var result = Run("""
            #nullable enable
            using NetWiv.Desktop; using System.Collections.Generic;
            public sealed record Page<T>(T Value, List<Page<T>> Children);
            public sealed record Both(Page<long> Exact, Page<string?> Text);
            public static class C { [DesktopEndpoint("generic")] public static Both Echo(Both value) => value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        var ts = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains("\"value\": DecimalString", ts);
        Assert.Contains("\"value\": string | null", ts);
        Assert.Contains("\"children\": ReadonlyArray<Dto", ts);
        Assert.Contains(result.Sources, source => source.Contains("new global::Page<long>(p_Value, p_Children)", StringComparison.Ordinal));
    }

    [Fact]
    public void ExpandingGenericRecursionIsDiagnosedWithoutUnboundedGeneration()
    {
        var result = Run("""
            #nullable enable
            using NetWiv.Desktop; using System.Collections.Generic;
            public sealed record Growing<T>(Growing<List<T>>? Next);
            public static class C { [DesktopEndpoint("expanding")] public static Growing<int> Echo(Growing<int> value) => value; }
            """);
        Assert.Contains(result.Diagnostics, item => item.Id == "NWD003" && item.GetMessage().Contains("128", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Sources, source => source.Contains("class DesktopEndpoints", StringComparison.Ordinal));
    }

    [Fact]
    public void ClosedGenericCustomCollectionsAreNotMistakenForObjectDtos()
    {
        var result = Run("""
            using NetWiv.Desktop; using System.Collections; using System.Collections.Generic;
            public sealed class Sequence<T> : IEnumerable<T> {
                public int Count {get;set;}
                public IEnumerator<T> GetEnumerator() => throw null!;
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }
            public static class C { [DesktopEndpoint("bad")] public static Sequence<int> Echo(Sequence<int> value) => value; }
            """);
        Assert.Contains(result.Diagnostics, item => item.Id == "NWD003");
    }

    [Fact]
    public void TaggedRootsEmitOneCodecGraphWithDistinctStringAndIntegerTags()
    {
        var result = Run("""
            #nullable enable
            using NetWiv.Desktop; using System.Collections.Generic; using System.Text.Json.Serialization;
            [JsonPolymorphic(TypeDiscriminatorPropertyName="kind", IgnoreUnrecognizedTypeDiscriminators=false, UnknownDerivedTypeHandling=JsonUnknownDerivedTypeHandling.FailSerialization)]
            [JsonDerivedType(typeof(Text), "1"), JsonDerivedType(typeof(Count), 1)]
            public abstract record Item(string? Note);
            public sealed record Text(string Value, Item? Next, string? Note) : Item(Note);
            public sealed record Count(long Value, string? Note) : Item(Note);
            public sealed record Envelope<T>(List<T> Items);
            public static class C { [DesktopEndpoint("tagged")] public static Envelope<Item?> Echo(Envelope<Item?> value) => value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        var ts = contract.RootElement.GetProperty("typescript").GetString()!;
        Assert.Contains(" & { \"kind\": \"1\" })", ts);
        Assert.Contains(" & { \"kind\": 1 })", ts);
        using var schema = JsonDocument.Parse(contract.RootElement.GetProperty("schema").GetString()!);
        var variants = schema.RootElement.GetProperty("definitions").EnumerateObject()
            .Select(item => item.Value).First(item => item.TryGetProperty("oneOf", out _)).GetProperty("oneOf");
        Assert.Equal(JsonValueKind.String, variants[0].GetProperty("properties").GetProperty("kind").GetProperty("const").ValueKind);
        Assert.Equal(JsonValueKind.Number, variants[1].GetProperty("properties").GetProperty("kind").GetProperty("const").ValueKind);
        Assert.All(variants.EnumerateArray(), variant => Assert.False(variant.GetProperty("additionalProperties").GetBoolean()));
    }

    [Fact]
    public void TaggedInterfacesDefaultMetadataNameAndClosedGenericVariantsCompile()
    {
        var result = Run("""
            using NetWiv.Desktop; using System.Text.Json.Serialization;
            [JsonPolymorphic, JsonDerivedType(typeof(Entry<int>), -1)] public interface IItem { }
            public sealed record Entry<T>(T Value) : IItem;
            public static class C { [DesktopEndpoint("tagged")] public static IItem Echo(IItem value) => value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
        using var contract = Contract(result);
        Assert.Contains("\"$type\": -1", contract.RootElement.GetProperty("typescript").GetString());
    }

    [Fact]
    public void TaggedContractsEscapeCSharpLiteralsIndependentlyOfJsonAndKeepSignedTagExtremes()
    {
        var result = Run("""
            using NetWiv.Desktop; using System.Text.Json.Serialization;
            [JsonPolymorphic(TypeDiscriminatorPropertyName="kind\u2028")]
            [JsonDerivedType(typeof(Text), "line\n\u2029"), JsonDerivedType(typeof(Count), int.MinValue)]
            public interface Root { }
            public sealed record Text(string Value) : Root;
            public sealed record Count(int Value) : Root;
            public static class C { [DesktopEndpoint("escaped")] public static Root Echo(Root value) => value; }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), item => item.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"leaf\")] public class Root {} public sealed class Leaf : Root {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf))] public abstract class Root {} public sealed class Leaf : Root {}")]
    [InlineData("[JsonPolymorphic(IgnoreUnrecognizedTypeDiscriminators=true), JsonDerivedType(typeof(Leaf), \"leaf\")] public abstract class Root {} public sealed class Leaf : Root {}")]
    [InlineData("[JsonPolymorphic(UnknownDerivedTypeHandling=JsonUnknownDerivedTypeHandling.FallBackToBaseType), JsonDerivedType(typeof(Leaf), \"leaf\")] public abstract class Root {} public sealed class Leaf : Root {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"same\"), JsonDerivedType(typeof(Other), \"same\")] public abstract class Root {} public sealed class Leaf : Root {} public sealed class Other : Root {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"a\"), JsonDerivedType(typeof(Leaf), \"b\")] public abstract class Root {} public sealed class Leaf : Root {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"leaf\")] public abstract class Root {} public class Leaf : Root {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"leaf\")] public abstract class Root {} public sealed class Leaf {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"leaf\")] public interface Root : System.Collections.Generic.IEnumerable<int> {} public sealed class Leaf : System.Collections.Generic.List<int>, Root {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"leaf\")] public interface Root {} public sealed class Leaf : System.Collections.Generic.List<int>, Root {}")]
    [InlineData("[JsonPolymorphic(TypeDiscriminatorPropertyName=\"$values\"), JsonDerivedType(typeof(Leaf), \"leaf\")] public abstract class Root {} public sealed class Leaf : Root {}")]
    [InlineData("[JsonPolymorphic(TypeDiscriminatorPropertyName=\"kind\"), JsonDerivedType(typeof(Leaf), \"leaf\")] public abstract class Root {} public sealed class Leaf : Root { public Root? Next {get;set;} public string Kind {get;set;} = \"\"; }")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"leaf\")] public interface Root {} [JsonPolymorphic, JsonDerivedType(typeof(Other), \"other\")] public sealed class Leaf : Root {} public sealed class Other {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"leaf\"), JsonNumberHandling((JsonNumberHandling)8)] public abstract class Root {} public sealed class Leaf : Root {}")]
    [InlineData("[JsonDerivedType(typeof(Leaf), \"leaf\")] public abstract class Root {} public sealed class Leaf : Root {}")]
    [InlineData("[JsonPolymorphic] public abstract class Root {}")]
    [InlineData("[JsonPolymorphic, JsonDerivedType(typeof(Leaf), \"leaf\")] public abstract class Root {} [JsonConverter(typeof(JsonStringEnumConverter))] public sealed class Leaf : Root {}")]
    public void UnsupportedTaggedShapesFailBeforePublishingFrontendContract(string declaration)
    {
        var result = Run("#nullable enable\nusing NetWiv.Desktop; using System.Text.Json.Serialization; " + declaration +
            " public static class C { [DesktopEndpoint(\"bad\")] public static Root Echo(Root value) => value; }");
        Assert.Contains(result.Diagnostics, item => item.Id == "NWD003");
        Assert.DoesNotContain(result.Sources, source => source.Contains("netwiv-desktop-contract-v1", StringComparison.Ordinal));
    }
}
