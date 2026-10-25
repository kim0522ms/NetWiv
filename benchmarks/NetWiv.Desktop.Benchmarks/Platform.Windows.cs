using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static class BenchmarkPlatform
{
    internal static IDesktopBackend CreateBackend() => OperatingSystem.IsWindows()
        ? new WindowsDesktopBackend() : throw new PlatformNotSupportedException("Use the Linux benchmark project on Linux.");
    internal static WebViewOptions CreateWebViewOptions(string profile, string localPath,
        Func<ResourceRequest, CancellationToken, ValueTask<ResourceResponse>> resource)
        => new() { ProfileDirectory = profile, LocalPath = localPath, ResourceHandler = resource };
    internal static ValueTask VerifyMainProfileAsync(DesktopWindow main, string profile) => ValueTask.CompletedTask;
}
