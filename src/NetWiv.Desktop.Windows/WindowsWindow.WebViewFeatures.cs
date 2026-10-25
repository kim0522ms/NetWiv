using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IWebViewFeaturesHost
{
    private bool _loading;
    WebViewCapabilities IWebViewFeaturesHost.Capabilities => WebViewCapabilities.History | WebViewCapabilities.Zoom
        | (_webOptions.DevTools ? WebViewCapabilities.DevTools : 0)
        | WebViewCapabilities.ChildViews | WebViewCapabilities.Reparent | WebViewCapabilities.PersistentProfiles | WebViewCapabilities.EphemeralProfiles;

    ValueTask<WebViewSnapshot> IWebViewFeaturesHost.GetSnapshotAsync() => _backend.Dispatcher.InvokeAsync(() =>
    {
        ThrowIfClosed();
        NativeMethods.Check(_webView!.GetCanGoBack(out int back));
        NativeMethods.Check(_webView.GetCanGoForward(out int forward));
        NativeMethods.Check(_controller!.GetZoomFactor(out double zoom));
        // WebView2 does not expose DevTools window state; do not substitute the last open request.
        return new WebViewSnapshot(ReadSource(_webView), _loading, back != 0, forward != 0, zoom, null);
    });

    public ValueTask ReloadAsync() => OnUi(() => { Invalidate(); NativeMethods.Check(_webView!.Reload()); });
    public ValueTask StopAsync() => OnUi(() => NativeMethods.Check(_webView!.Stop()));
    public ValueTask GoBackAsync() => OnUi(() =>
    {
        NativeMethods.Check(_webView!.GetCanGoBack(out int available));
        if (available == 0) throw new InvalidOperationException("The WebView has no previous history entry.");
        Invalidate();
        NativeMethods.Check(_webView.GoBack());
    });
    public ValueTask GoForwardAsync() => OnUi(() =>
    {
        NativeMethods.Check(_webView!.GetCanGoForward(out int available));
        if (available == 0) throw new InvalidOperationException("The WebView has no next history entry.");
        Invalidate();
        NativeMethods.Check(_webView.GoForward());
    });
    public ValueTask SetZoomAsync(double factor) => OnUi(() =>
    {
        if (!double.IsFinite(factor) || factor <= 0) throw new ArgumentOutOfRangeException(nameof(factor));
        NativeMethods.Check(_controller!.SetZoomFactor(factor));
    });
    public ValueTask SetDevToolsAsync(bool open) => OnUi(() =>
    {
        if (!open) throw new NotSupportedException("WebView2 exposes opening DevTools, but does not expose closing its window.");
        if (!_webOptions.DevTools) throw new NotSupportedException("Developer tools were disabled when this WebView was created.");
        NativeMethods.Check(_webView!.OpenDevToolsWindow());
    });
}
