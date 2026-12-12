using System.Text;
using NetWiv.Desktop.Integration;

internal static class PipeIdentityTests
{
    internal static void Run()
    {
        var first = SingleInstanceSession.PipeIdentity("org.netwiv.fixture", "synthetic-user");
        Check(first == SingleInstanceSession.PipeIdentity("org.netwiv.fixture", "synthetic-user"), "Pipe identity must be deterministic.");
        Check(first.Name.Length == 26 && first.Name.StartsWith("nw1-", StringComparison.Ordinal)
            && first.Name[4..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'), "Pipe identity must fit 26 portable ASCII characters.");
        Check(first.Hash.Length == 64 && Convert.FromBase64String(first.Name[4..].Replace('-', '+').Replace('_', '/') + "==")
            .AsSpan().SequenceEqual(Convert.FromHexString(first.Hash).AsSpan(0, 16)), "The compact name must retain 128 digest bits and the lock the full digest.");
        Check(first != SingleInstanceSession.PipeIdentity("org.netwiv.other", "synthetic-user")
            && first != SingleInstanceSession.PipeIdentity("org.netwiv.fixture", "other-user")
            && SingleInstanceSession.PipeIdentity("org.netwiv.a", "bc") != SingleInstanceSession.PipeIdentity("org.netwiv.ab", "c"),
            "Application and user identity domains must remain distinct.");
        if (OperatingSystem.IsWindows()) return;
        // Synthetic standard-sized Apple root: no host path or identifier is retained.
        var appleRoot = "/" + new string('t', 47) + "/";
        Check(Encoding.UTF8.GetByteCount(appleRoot + "CoreFxPipe_" + first.Name) + 1 <= 104,
            "A standard-sized Apple temp root must leave room for the compact name and NUL.");
        SingleInstanceSession.ValidateUnixPipePath(first.Name, appleRoot);
        var maximum = OperatingSystem.IsMacOS() ? 103 : 107;
        var exactRoot = "/" + new string('t', maximum - "CoreFxPipe_".Length - first.Name.Length - 2) + "/";
        SingleInstanceSession.ValidateUnixPipePath(first.Name, exactRoot);
        Throws<PathTooLongException>(() => SingleInstanceSession.ValidateUnixPipePath(first.Name, exactRoot.Insert(1, "t")));
        Throws<PathTooLongException>(() => SingleInstanceSession.ValidateUnixPipePath(first.Name, "/" + new string('한', 40) + "/"));
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Throws<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
}
