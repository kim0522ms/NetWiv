namespace NetWiv.Desktop.Windows;

/// <summary>Selects the native WebView2 hosting model when each view is created.</summary>
public enum WindowsWebViewHosting
{
    /// <summary>Use composition for NativeFiles and windowed hosting for other drop modes.</summary>
    Automatic,
    /// <summary>Use windowed hosting. NativeFiles and native cursor overrides are unsupported.</summary>
    Windowed,
    /// <summary>Use composition hosting independently of the view's external drop mode.</summary>
    Composition
}

public sealed record WindowsDesktopBackendOptions
{
    public WindowsWebViewHosting WebViewHosting { get; init; } = WindowsWebViewHosting.Automatic;
}

public sealed partial class WindowsDesktopBackend
{
    private readonly WindowsWebViewHosting _webViewHosting;

    public WindowsDesktopBackend() : this(new WindowsDesktopBackendOptions()) { }

    public WindowsDesktopBackend(WindowsDesktopBackendOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.WebViewHosting)) throw new ArgumentOutOfRangeException(nameof(options), "Invalid Windows WebView hosting model.");
        _webViewHosting = options.WebViewHosting;
    }

    internal bool ResolveCompositionHosting(ExternalDropMode dropMode)
    {
        if (!Enum.IsDefined(dropMode)) throw new ArgumentOutOfRangeException(nameof(dropMode));
        if (_webViewHosting == WindowsWebViewHosting.Windowed && dropMode == ExternalDropMode.NativeFiles)
            throw new NotSupportedException("NativeFiles requires composition hosting and cannot be combined with explicit windowed hosting.");
        return _webViewHosting == WindowsWebViewHosting.Composition
            || _webViewHosting == WindowsWebViewHosting.Automatic && dropMode == ExternalDropMode.NativeFiles;
    }
}
