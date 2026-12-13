using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

public static class WindowsBrowserExtensions
{
    /// <summary>Installs an unpacked extension into an explicitly enabled WebView2 profile.
    /// Choose a trusted local folder. Persistent profiles keep the extension across launches.</summary>
    public static async ValueTask AddBrowserExtensionAsync(this DesktopWebView view, string folder, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        beforeAdmission.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal) || folder.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("Specify an absolute local extension directory.", nameof(folder));
        var path = Path.GetFullPath(folder);
        if (new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network ||
            !File.Exists(Path.Combine(path, "manifest.json")))
            throw new ArgumentException("A local unpacked extension with manifest.json is required.", nameof(folder));
        var operation = await view.Dispatcher.InvokeAsync(() =>
        {
            if (view.IsClosed) throw new ObjectDisposedException(nameof(DesktopWebView));
            return WindowsWindow.InstallExtension(view.Host, path);
        }, beforeAdmission).ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }
}

internal sealed partial class WindowsWindow
{
    internal static Task InstallExtension(IWebViewHost target, string path)
    {
        if (target is not INativeWindowHandle window || !Windows.TryGetValue(window.Handle, out var host) || !host._backend.Dispatcher.CheckAccess())
            throw new NotSupportedException("A live WebView2 profile is required.");
        host.ThrowIfClosed();
        if (host._webOptions.Context?.BrowserExtensionsEnabled != true || host._profile is not IProfile7 profile)
            throw new NotSupportedException("Enable browser extensions on a supported WebView2 profile.");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AddExtensionHandler? handler = null;
        handler = new AddExtensionHandler((error, result) =>
        {
            host._scriptCallbacks.Remove(handler!);
            if (error < 0) completion.TrySetException(Marshal.GetExceptionForHR(error)!);
            else if (result == 0) completion.TrySetException(new InvalidOperationException("WebView2 returned no installed extension."));
            else completion.TrySetResult();
        });
        host._scriptCallbacks.Add(handler);
        try { NativeMethods.Check(profile.AddBrowserExtension(path, handler)); }
        catch { host._scriptCallbacks.Remove(handler); throw; }
        host._browserOperations.Add(completion.Task, completion);
        _ = host.RetireBrowserOperationAsync(completion.Task);
        return completion.Task;
    }
}
