internal static class MacBenchmarkEntryPoint
{
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--test-preflight"]) return TestPreflight();
            if (!OperatingSystem.IsMacOSVersionAtLeast(14))
                throw new PlatformNotSupportedException("Comparable named WK data stores require macOS 14 or later.");
            MacBenchmarkNative.VerifyApplicationIdentity();
            if (args is ["--cleanup-profile", var profile])
            {
                MacBenchmarkNative.CleanupProfile(MacBenchmarkProfile.Identifier(profile));
                return 0;
            }
            if (args.Length != 0) throw new ArgumentException("Unknown benchmark arguments.");
            Measurements.AdapterSuffix = ForegroundAdapterSuffix;
            Measurements.ForegroundPreflight = MacBenchmarkNative.VerifyForegroundAsync;
            return Program.Main();
        }
        catch (Exception error) { Console.Error.WriteLine(error.GetType().Name + ": " + error.Message); return 1; }
    }

    private const string ForegroundAdapterSuffix = """

        if (location.pathname === '/' || location.pathname === '/index.html') {
          try {
            await invoke('control', 'foreground_preflight');
            if (document.visibilityState !== 'visible')
              throw new Error('The initial macOS benchmark document must be visible. No performance measurements were accepted.');
          } catch (error) {
            const failure = new Error('The initial macOS benchmark foreground/visibility preflight is unavailable. No performance measurements were accepted. ' + String(error));
            await invoke('failure', String(failure));
            throw failure;
          }
        }
        """;

    private static int TestPreflight()
    {
        if (Measurements.AdapterSuffix is not null || Measurements.ForegroundPreflight is not null)
            throw new InvalidOperationException("The benchmark preflight must be opt-in.");
        const string adapter = "export const unchanged = true;";
        if (!Measurements.Asset("/adapter.js", adapter).AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(adapter)))
            throw new InvalidOperationException("An absent preflight changed the default adapter.");
        try
        {
            new Measurements().Control("foreground_preflight", _ => ValueTask.CompletedTask).AsTask().GetAwaiter().GetResult();
            throw new InvalidOperationException("An absent foreground hook was accepted.");
        }
        catch (InvalidOperationException error) when (error.Message == "No benchmark foreground preflight is configured.") { }
        Console.WriteLine("PASS: absent benchmark foreground hooks preserve the default adapter and reject an unconfigured check");
        return 0;
    }
}
