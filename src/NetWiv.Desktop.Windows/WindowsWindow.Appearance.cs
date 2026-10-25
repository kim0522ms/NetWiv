using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IWebViewAppearanceHost, IWebViewPrintHost
{
    private bool _supportsUserAgent;
    private string? _defaultUserAgent;

    WebViewAppearanceCapabilities IWebViewAppearanceHost.Capabilities => (_supportsUserAgent ? WebViewAppearanceCapabilities.UserAgent : 0)
        | (_controller is ICoreWebView2Controller2 ? WebViewAppearanceCapabilities.BackgroundColor : 0);
    WebViewPrintCapabilities IWebViewPrintHost.Capabilities => _webView is IWebView16 ? WebViewPrintCapabilities.SystemDialog | WebViewPrintCapabilities.BrowserDialog : 0;

    private void InitializeAppearance(ICoreWebView2Settings settings)
    {
        if (settings is ISettings2 extended)
        {
            _supportsUserAgent = true;
            NativeMethods.Check(extended.GetUserAgent(out nint value));
            try { _defaultUserAgent = Marshal.PtrToStringUni(value); }
            finally { Marshal.FreeCoTaskMem(value); }
            if (_webOptions.UserAgent is { } userAgent) { ValidateUserAgent(userAgent); NativeMethods.Check(extended.SetUserAgent(userAgent)); }
        }
        else if (_webOptions.UserAgent is not null) throw new NotSupportedException("This WebView2 runtime cannot set a custom user agent.");
    }

    private static void ValidateUserAgent(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\0', '\r', '\n']) >= 0) throw new ArgumentException("A user agent must be nonempty and contain no header separators.");
    }

    public ValueTask SetUserAgentAsync(string? userAgent) => OnUi(() =>
    {
        if (userAgent is not null) ValidateUserAgent(userAgent);
        NativeMethods.Check(_webView!.GetSettings(out ICoreWebView2Settings? settings));
        try
        {
            if (settings is not ISettings2 extended || _defaultUserAgent is null) throw new NotSupportedException("This WebView2 runtime cannot set a custom user agent.");
            NativeMethods.Check(extended.SetUserAgent(userAgent ?? _defaultUserAgent));
        }
        finally { Release(settings); }
    });

    private void SetBackgroundNative(RgbaColor color)
    {
        if (color.Alpha is not (0 or 255)) throw new NotSupportedException("WebView2 supports fully transparent or fully opaque backgrounds.");
        if (_controller is not ICoreWebView2Controller2 extended) throw new NotSupportedException("This WebView2 runtime cannot change the background color.");
        NativeMethods.Check(extended.SetDefaultBackgroundColor(new WebViewColor { A = color.Alpha, R = color.Red, G = color.Green, B = color.Blue }));
    }
    public ValueTask SetBackgroundColorAsync(RgbaColor color) => OnUi(() => SetBackgroundNative(color));
    public ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog) => OnUi(() =>
    {
        if (!Enum.IsDefined(dialog)) throw new ArgumentOutOfRangeException(nameof(dialog));
        if (_webView is not IWebView16 extended) throw new NotSupportedException("This WebView2 runtime cannot show print dialogs.");
        NativeMethods.Check(extended.ShowPrintUI(dialog == WebViewPrintDialog.Browser ? 0 : 1));
    });
}
