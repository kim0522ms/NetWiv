using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static class BenchmarkPlatform
{
    internal static IDesktopBackend CreateBackend() => new MacOSDesktopBackend(MacBenchmarkProfile.ApplicationId);
    internal static WebViewOptions CreateWebViewOptions(string profile, string localPath,
        Func<ResourceRequest, CancellationToken, ValueTask<ResourceResponse>> resource) => new()
        {
            Context = new BrowserContextOptions { Ephemeral = false, ProfileId = MacBenchmarkProfile.ProfileId(profile) },
            LocalPath = localPath, ResourceHandler = resource
        };
    internal static async ValueTask VerifyMainProfileAsync(DesktopWindow main, string profile)
    {
        await main.Dispatcher.InvokeAsync(() =>
        {
            if (main.Host is not INativeWindowHandle { Platform: "macos" } native)
                throw new InvalidOperationException("The benchmark requires an AppKit window.");
            MacBenchmarkNative.VerifyProfile(native.Handle, MacBenchmarkProfile.Identifier(profile));
            return true;
        });
    }
}
