using System.Security.Cryptography;
using System.Text;

internal static class MacBenchmarkProfile
{
    internal const string ApplicationId = "org.netwiv.benchmark";
    internal static string ProfileId(string profile)
    {
        var name = Path.GetFileName(profile);
        if (!Guid.TryParseExact(name, "N", out var identifier)) throw new ArgumentException("A fresh benchmark GUID is required.");
        return identifier.ToString("N");
    }
    // Match the backend's application-scoped NSUUID, including .NET Guid byte order.
    internal static Guid Identifier(string profile) => new(SHA256.HashData(
        Encoding.UTF8.GetBytes(ApplicationId + "\0" + ProfileId(profile))).AsSpan(0, 16));
}
