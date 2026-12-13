using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace NetWiv.Desktop.Generators.Tests;

public sealed partial class GeneratorTests
{
    [Fact]
    public void HotReloadFingerprintMatchesExportedPayloadAndIgnoresMethodBodies()
    {
        const string source = """
            using NetWiv.Desktop;
            [assembly: EventPayload("changed", typeof(int))]
            public record Request(string Value);
            public static class Commands {
                [DesktopEndpoint("echo")] public static string Run(Request request) => request.Value;
            }
            """;
        var plain = Run(source);
        Assert.DoesNotContain(plain.Sources, s => s.Contains("MetadataUpdateHandler", StringComparison.Ordinal));
        var original = Fingerprint(source);
        Assert.Equal(original, Fingerprint(source.Replace("=> request.Value;", "=> request.Value.Trim();")));
        Assert.NotEqual(original, Fingerprint(source.Replace("echo", "rename")));
        Assert.NotEqual(original, Fingerprint(source.Replace("Value", "Message")));
        Assert.NotEqual(original, Fingerprint(source.Replace("typeof(int)", "typeof(string)")));

        static string Fingerprint(string code)
        {
            var options = new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: ["NETWIV_DEVELOPMENT_HOT_RELOAD"]);
            var result = Run(options, code);
            Assert.Empty(result.Diagnostics);
            Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
            using var exported = Contract(result);
            var bytes = Encoding.UTF8.GetBytes(exported.RootElement.GetRawText());
            var fingerprint = Convert.ToBase64String(SHA256.HashData(bytes));
            var handler = result.Sources.Single(s => s.Contains("MetadataUpdateHandler", StringComparison.Ordinal));
            Assert.Contains(fingerprint, handler);
            Assert.DoesNotContain(Convert.ToBase64String(bytes), handler);
            return fingerprint;
        }
    }
}
