namespace NetWiv.Desktop.MacOS;

public sealed partial class MacOSDesktopBackend
{
    internal MacOSWindowHost? CursorLockOwner;
}

internal sealed partial class MacOSWindowHost : IWindowInteractionHost, IWebViewAppearanceHost, IWebViewPrintHost
{
    private MacOSWindowHost? ownerWindow;
    private readonly HashSet<MacOSWindowHost> ownedWindows = [];
    WindowInteractionCapabilities IWindowInteractionHost.Capabilities => WindowInteractionCapabilities.CursorIcon |
        WindowInteractionCapabilities.CursorVisibility | WindowInteractionCapabilities.CursorPosition |
        WindowInteractionCapabilities.CursorGrab | WindowInteractionCapabilities.HitTest | WindowInteractionCapabilities.MoveDrag |
        WindowInteractionCapabilities.Attention | WindowInteractionCapabilities.Badge | WindowInteractionCapabilities.Workspaces |
        WindowInteractionCapabilities.TitleBar | WindowInteractionCapabilities.Owner;
    WebViewAppearanceCapabilities IWebViewAppearanceHost.Capabilities => WebViewAppearanceCapabilities.UserAgent | WebViewAppearanceCapabilities.BackgroundColor;
    WebViewPrintCapabilities IWebViewPrintHost.Capabilities => WebViewPrintCapabilities.SystemDialog;

    public ValueTask SetCursorAsync(CursorIcon icon)
    {
        if (icon is CursorIcon.Move or CursorIcon.Wait or CursorIcon.Help or CursorIcon.ResizeNorthEastSouthWest or CursorIcon.ResizeNorthWestSouthEast)
            throw new NotSupportedException("The macOS 12 public cursor set does not include the requested cursor shape.");
        if (!Enum.IsDefined(icon)) throw new ArgumentOutOfRangeException(nameof(icon));
        return Mutate(() => AppleNative.WindowCursor(_native, (int)icon));
    }
    public ValueTask SetCursorVisibleAsync(bool visible) => Mutate(() => AppleNative.WindowCursorVisible(_native, visible ? 1 : 0));
    public ValueTask SetCursorPositionAsync(PhysicalPoint clientPosition) => Mutate(() => AppleNative.WindowCursorPosition(_native, clientPosition.X, clientPosition.Y));
    public ValueTask SetCursorGrabAsync(CursorGrabMode mode)
    {
        if (mode == CursorGrabMode.Confined) throw new NotSupportedException("AppKit does not expose pointer confinement to a window rectangle.");
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        return Mutate(() =>
        {
            if (mode == CursorGrabMode.None && !ReferenceEquals(_backend.CursorLockOwner, this)) return 1;
            if (mode == CursorGrabMode.Locked && _backend.CursorLockOwner is { } other && !ReferenceEquals(other, this))
                throw new InvalidOperationException("Another window owns the process cursor lock.");
            var result = AppleNative.WindowCursorLock(_native, mode == CursorGrabMode.Locked ? 1 : 0);
            if (result != 0) _backend.CursorLockOwner = mode == CursorGrabMode.Locked ? this : null;
            return result;
        });
    }
    public ValueTask SetHitTestVisibleAsync(bool visible) => Mutate(() => AppleNative.WindowHitTest(_native, visible ? 1 : 0));
    public ValueTask BeginMoveDragAsync() => Mutate(() => AppleNative.WindowMoveDrag(_native));
    public ValueTask BeginResizeDragAsync(ResizeEdge edge) => throw new NotSupportedException("AppKit has no public API to begin interactive resize at a selected edge.");
    public ValueTask SetAttentionAsync(UserAttentionKind kind, bool requested)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        return Mutate(() => AppleNative.WindowAttention(_native, kind == UserAttentionKind.Critical ? 1 : 0, requested ? 1 : 0));
    }
    public ValueTask SetTaskbarProgressAsync(TaskbarProgress progress) =>
        throw new NotSupportedException("AppKit has no public per-window taskbar progress indicator.");
    public ValueTask SetBadgeAsync(string? text)
    {
        if (text?.Contains('\0') == true) throw new ArgumentException("A badge cannot contain NUL.", nameof(text));
        return Mutate(() => AppleNative.WindowBadge(_native, text));
    }
    public ValueTask SetVisibleOnAllWorkspacesAsync(bool visible) => Mutate(() => AppleNative.WindowWorkspaces(_native, visible ? 1 : 0));
    public ValueTask SetTitleBarStyleAsync(WindowTitleBarStyle style)
    {
        if (!Enum.IsDefined(style)) throw new ArgumentOutOfRangeException(nameof(style));
        return MutateWindow(() => AppleNative.WindowTitlebar(_native, (int)style), WindowEventKind.GeometryChanged);
    }
    public ValueTask SetOwnerAsync(IWindowHost? owner)
    {
        if (owner is not null && owner is not MacOSWindowHost) throw new ArgumentException("A window owner must be a macOS window.", nameof(owner));
        return Mutate(() =>
        {
            var target = (MacOSWindowHost?)owner;
            if (target is not null)
            {
                target.EnsureOpen();
                if (!ReferenceEquals(target._backend, _backend) || ReferenceEquals(target, this))
                    throw new ArgumentException("An owner must be another window in this desktop session.", nameof(owner));
                for (var ancestor = target; ancestor is not null; ancestor = ancestor.ownerWindow)
                    if (ReferenceEquals(ancestor, this)) throw new ArgumentException("A window owner cannot create a cycle.", nameof(owner));
            }
            var result = AppleNative.WindowOwner(_native, target?._native ?? 0);
            if (result < 0)
            {
                CloseOnUi();
                throw new InvalidOperationException("AppKit owner mutation and rollback failed.");
            }
            if (result != 0)
            {
                ownerWindow?.ownedWindows.Remove(this);
                ownerWindow = target;
                target?.ownedWindows.Add(this);
            }
            return result;
        });
    }
    public ValueTask SetUserAgentAsync(string? userAgent)
    {
        if (userAgent?.Contains('\0') == true) throw new ArgumentException("A user agent cannot contain NUL.", nameof(userAgent));
        return Mutate(() => AppleNative.WebViewUserAgent(_native, userAgent));
    }
    public ValueTask SetBackgroundColorAsync(RgbaColor color) => Mutate(() => AppleNative.WebViewBackground(_native, color.Red, color.Green, color.Blue, color.Alpha));
    public ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog) => dialog == WebViewPrintDialog.System
        ? Mutate(() => AppleNative.WebViewPrint(_native)) : throw new NotSupportedException("WKWebView provides an AppKit print dialog, without a browser print-preview API.");

    private void ApplyInitialAppearanceOnUi()
    {
        if (_options.UserAgent?.Contains('\0') == true) throw new ArgumentException("A user agent cannot contain NUL.", nameof(_options));
        if (_options.UserAgent is { } agent) Check(AppleNative.WebViewUserAgent(_native, agent));
        if (_options.BackgroundColor is { } color) Check(AppleNative.WebViewBackground(_native, color.Red, color.Green, color.Blue, color.Alpha));
    }
}
