namespace NetWiv.Desktop;

public readonly record struct LogicalSize(double Width, double Height);
public readonly record struct LogicalPoint(double X, double Y);
public readonly record struct LogicalRect(double X, double Y, double Width, double Height);
public readonly record struct PhysicalPoint(int X, int Y);
public readonly record struct PhysicalSize(int Width, int Height);

/// <summary>Local-coordinate conversion. Screen origins remain native desktop coordinates.</summary>
public static class DpiCoordinates
{
    public static PhysicalPoint ToPhysical(LogicalPoint point, double scale) =>
        new(Round(point.X, scale), Round(point.Y, scale));
    public static PhysicalSize ToPhysical(LogicalSize size, double scale) =>
        new(Round(size.Width, scale), Round(size.Height, scale));
    public static LogicalPoint ToLogical(PhysicalPoint point, double scale)
    {
        ValidateScale(scale);
        return new(point.X / scale, point.Y / scale);
    }
    public static LogicalSize ToLogical(PhysicalSize size, double scale)
    {
        ValidateScale(scale);
        return new(size.Width / scale, size.Height / scale);
    }
    private static int Round(double value, double scale)
    {
        ValidateScale(scale);
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return checked((int)Math.Round(value * scale, MidpointRounding.AwayFromZero));
    }
    private static void ValidateScale(double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0) throw new ArgumentOutOfRangeException(nameof(scale));
    }
}

public enum WindowState { Normal, Minimized, Maximized, Fullscreen }
public enum WindowEffect { None, Blur, Acrylic, Mica }

[Flags]
public enum WindowCapabilities
{
    None = 0, Position = 1, Minimize = 2, Maximize = 4, Fullscreen = 8,
    SizeConstraints = 16, Decorations = 32, Resizable = 64, AlwaysOnTop = 128,
    Enabled = 256, Effects = 512, Visibility = 1024, Focus = 2048, Focusable = 4096
}

/// <summary>OS-observed state. Position is absent where the compositor does not expose global positioning.</summary>
public sealed record WindowSnapshot(PhysicalPoint? Position, LogicalSize OuterSize, LogicalSize ClientSize,
    double ScaleFactor, WindowState State, bool Visible, bool Focused, bool Decorated,
    bool Resizable, bool AlwaysOnTop, bool Enabled)
{
    /// <summary>OS activation/keyboard-focus policy, independently of actual Focused and renderer
    /// logical focus. Null when the backend does not report this native policy.</summary>
    public bool? Focusable { get; init; }
}

public sealed record WindowSizeConstraints(LogicalSize? Minimum = null, LogicalSize? Maximum = null);
public enum WindowEventKind { GeometryChanged, ScaleChanged, StateChanged, FocusChanged, VisibilityChanged }
public sealed record WindowEvent(WindowEventKind Kind, WindowSnapshot Snapshot);

/// <summary>Optional OS window services. Unsupported capabilities must throw NotSupportedException.</summary>
public interface IWindowFeaturesHost
{
    WindowCapabilities Capabilities { get; }
    ValueTask<WindowSnapshot> GetSnapshotAsync();
    ValueTask SetClientSizeAsync(LogicalSize size);
    ValueTask SetPositionAsync(PhysicalPoint position);
    ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints);
    ValueTask SetStateAsync(WindowState state);
    ValueTask SetVisibleAsync(bool visible);
    ValueTask SetDecorationsAsync(bool decorated);
    ValueTask SetResizableAsync(bool resizable);
    ValueTask SetAlwaysOnTopAsync(bool alwaysOnTop);
    ValueTask SetEnabledAsync(bool enabled);
    ValueTask SetFocusableAsync(bool focusable) => throw new NotSupportedException("The backend does not support focusability.");
    ValueTask CenterAsync();
    ValueTask SetEffectsAsync(WindowEffect effect);
}

[Flags]
public enum WebViewCapabilities
{
    None = 0, History = 1, Zoom = 2, DevTools = 4, ChildViews = 8,
    Reparent = 16, PersistentProfiles = 32, EphemeralProfiles = 64, CloseDevTools = 128
}

public sealed record WebViewSnapshot(Uri? Source, bool Loading, bool CanGoBack, bool CanGoForward,
    double ZoomFactor, bool? DevToolsOpen);

public interface IWebViewFeaturesHost
{
    WebViewCapabilities Capabilities { get; }
    ValueTask<WebViewSnapshot> GetSnapshotAsync();
    ValueTask ReloadAsync();
    ValueTask StopAsync();
    ValueTask GoBackAsync();
    ValueTask GoForwardAsync();
    ValueTask SetZoomAsync(double factor);
    ValueTask SetDevToolsAsync(bool open);
}

/// <summary>A child is owned by its current native parent. Reparent commits ownership only after OS success.</summary>
public interface IChildWebViewHost : IWebViewHost
{
    IWindowHost Parent { get; }
    ValueTask SetBoundsAsync(LogicalRect bounds);
    ValueTask SetVisibleAsync(bool visible);
    ValueTask ReparentAsync(IWindowHost parent, LogicalRect bounds);
    /// <summary>Repeat the native current-document handshake after managed ownership commits.</summary>
    ValueTask RefreshDocumentAsync();
    /// <summary>Repeat the handshake and wait for a slow document. Cancellation means that the view is closing:
    /// revoke the pending document and return, even if its renderer never answers.</summary>
    ValueTask RefreshDocumentAsync(CancellationToken closing) => RefreshDocumentAsync();
    ValueTask CloseAsync();
}

public interface IChildWebViewFactory
{
    ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds,
        WebViewCallbacks callbacks, CancellationToken beforeAdmission = default);
    /// <summary>One-time child focus entry, only within an already active eligible parent.
    /// Does not activate a parent or retry later. The ordinary overload does not request focus.</summary>
    ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds,
        WebViewCallbacks callbacks, bool initiallyFocused, CancellationToken beforeAdmission = default) => initiallyFocused
            ? throw new NotSupportedException("The backend does not support initial child focus.")
            : CreateWebViewAsync(options, bounds, callbacks, beforeAdmission);
}

/// <summary>Immutable browser-context key. Equal keys may share a context; conflicting persistent settings must fail.</summary>
public sealed record BrowserContextOptions
{
    public string ProfileId { get; init; } = "default";
    /// <summary>Persistent profile root. The backend uses its ProfileId child directory.</summary>
    public string? Directory { get; init; }
    /// <summary>Preferred browser language, or null for the engine default. On Linux the first
    /// created context fixes this choice for the process; later conflicting choices fail,
    /// including default versus explicit language, even after all sessions close.</summary>
    public string? Language { get; init; }
    public bool Ephemeral { get; init; } = true;
    /// <summary>Windows general autofill policy shared by this browser profile, independently of
    /// password autosave. Null never writes the setting and does not guarantee persistence
    /// across native controller/profile recreation. Live NetWiv owners
    /// in this process must agree, including null versus an explicit value. Callers sharing
    /// a persistent profile across processes must coordinate the shared policy themselves.
    /// Explicit requests reject on unsupported backends.</summary>
    public bool? GeneralAutofillEnabled { get; init; }
    /// <summary>Enable WebView2 browser extensions for this profile.</summary>
    public bool BrowserExtensionsEnabled { get; init; }
    /// <summary>Request Fluent overlay scrollbars from WebView2.</summary>
    public bool FluentScrollbars { get; init; }
    public Uri? Proxy { get; init; }
    /// <summary>Individual engine argument tokens, never shell source. The context key includes every token in order.</summary>
    public IReadOnlyList<string> AdditionalBrowserArguments { get; init; } = Array.Empty<string>();
}

/// <summary>Statically composed lifetime participation. Start runs after the native pump is ready;
/// Stop runs in reverse registration order before native teardown, including partial startup failure.</summary>
public interface IDesktopLifecycle
{
    ValueTask StartAsync(DesktopSession session, CancellationToken cancellationToken);
    ValueTask StopAsync(DesktopSession session, CancellationToken cancellationToken);
}
