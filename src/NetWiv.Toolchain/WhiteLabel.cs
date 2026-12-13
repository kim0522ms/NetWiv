namespace NetWiv.Toolchain;

internal static class WhiteLabel
{
    // Equal widths keep CLI metadata offsets and serialized string lengths intact.
    internal static string Identity(string value) => value
        .Replace("NETWIV", "APPWEB", StringComparison.Ordinal)
        .Replace("netwiv", "appweb", StringComparison.Ordinal)
        .Replace("NetWiv", "AppWeb", StringComparison.Ordinal);

    internal static string Frontend(string text) => text
        .Replace("netwiv-desktop.js", "appweb-desktop.js", StringComparison.Ordinal)
        .Replace("netwiv-desktop/", "appweb-desktop/", StringComparison.Ordinal)
        .Replace("__NETWIV_", "__APPWEB_", StringComparison.Ordinal)
        .Replace("netwiv:desktop-ready", "appweb:desktop-ready", StringComparison.Ordinal)
        .Replace("netwiv.localhost", "appweb.localhost", StringComparison.Ordinal)
        .Replace("netwiv://app", "appweb://app", StringComparison.Ordinal)
        .Replace("/_netwiv/", "/_appweb/", StringComparison.Ordinal)
        .Replace("netwiv:blazor-", "appweb:blazor-", StringComparison.Ordinal)
        .Replace("The NetWiv desktop bridge", "The desktop bridge", StringComparison.Ordinal)
        .Replace("NetWiv desktop", "Desktop application", StringComparison.Ordinal)
        .Replace("NetWiv Blazor", "Blazor application", StringComparison.Ordinal)
        .Replace("Starting NetWiv…", "Starting…", StringComparison.Ordinal);

    internal static void VerifyExecutable(string path)
    {
        using var stream = File.OpenRead(path);
        byte[] buffer = new byte[65536];
        int carry = 0, read;
        while ((read = stream.Read(buffer, carry, buffer.Length - carry)) != 0)
        {
            var bytes = buffer.AsSpan(0, carry + read);
            for (var i = 0; i < bytes.Length; i++)
                if (bytes[i] is >= (byte)'A' and <= (byte)'Z') bytes[i] |= 0x20;
            // Matching the bytes between the first and last letters covers both byte orders.
            if (bytes.IndexOf("netwiv"u8) >= 0 || bytes.IndexOf("n\0e\0t\0w\0i\0v"u8) >= 0 ||
                bytes.IndexOf("n\0\0\0e\0\0\0t\0\0\0w\0\0\0i\0\0\0v"u8) >= 0)
                throw new InvalidDataException($"White-label executable '{Path.GetFileName(path)}' still contains NetWiv. Check application literals, resources and dependencies.");
            carry = Math.Min(20, bytes.Length);
            bytes[^carry..].CopyTo(buffer);
        }
    }
}
