namespace NetWiv.Desktop.MacOS;

internal sealed partial class MacOSWindowHost
{
    private readonly MacWindowStateTransition stateTransition = new();
    private WindowSnapshot? previousSnapshot;
    private readonly HashSet<MacOSChildWebViewHost> children = [];
    WindowCapabilities IWindowFeaturesHost.Capabilities => WindowCapabilities.Position | WindowCapabilities.Minimize |
        WindowCapabilities.Maximize | WindowCapabilities.Fullscreen | WindowCapabilities.SizeConstraints |
        WindowCapabilities.Decorations | WindowCapabilities.Resizable | WindowCapabilities.AlwaysOnTop |
        WindowCapabilities.Enabled | WindowCapabilities.Effects | WindowCapabilities.Visibility | WindowCapabilities.Focus | WindowCapabilities.Focusable;
    internal WebViewCapabilities WebViewCapabilities => WebViewCapabilities.History | WebViewCapabilities.Zoom |
        WebViewCapabilities.ChildViews | WebViewCapabilities.Reparent | WebViewCapabilities.EphemeralProfiles |
        (OperatingSystem.IsMacOSVersionAtLeast(14) ? WebViewCapabilities.PersistentProfiles : WebViewCapabilities.None);
    WebViewCapabilities IWebViewFeaturesHost.Capabilities => WebViewCapabilities;

    ValueTask<WindowSnapshot> IWindowFeaturesHost.GetSnapshotAsync() => _backend.Dispatcher.InvokeAsync(SnapshotOnUi);
    ValueTask<WebViewSnapshot> IWebViewFeaturesHost.GetSnapshotAsync() => GetWebViewSnapshotAsync();

    internal WindowSnapshot SnapshotOnUi()
    {
        EnsureOpen();
        Check(AppleNative.WindowSnapshot(_native, out var native));
        return new WindowSnapshot(new PhysicalPoint(checked((int)Math.Round(native.X, MidpointRounding.AwayFromZero)),
                checked((int)Math.Round(native.Y, MidpointRounding.AwayFromZero))),
            new LogicalSize(native.OuterWidth, native.OuterHeight), new LogicalSize(native.ClientWidth, native.ClientHeight),
            native.Scale, (WindowState)native.State, native.Visible != 0, native.Focused != 0,
            native.Decorated != 0, native.Resizable != 0, native.Topmost != 0, native.Enabled != 0) { Focusable = native.Focusable != 0 };
    }

    internal void ApplyInitialOptionsOnUi(WindowOptions options)
    {
        if (options.Effect is WindowEffect.Acrylic or WindowEffect.Mica)
            throw new NotSupportedException("Acrylic and Mica are not AppKit effects. Use Blur.");
        Check(AppleNative.WindowDecorated(_native, options.Decorated ? 1 : 0));
        Check(AppleNative.WindowResizable(_native, options.Resizable ? 1 : 0));
        Check(AppleNative.WindowTopmost(_native, options.AlwaysOnTop ? 1 : 0));
        Check(AppleNative.WindowEnabled(_native, options.Enabled ? 1 : 0));
        Check(AppleNative.WindowFocusable(_native, options.Focusable ? 1 : 0));
        Check(AppleNative.WindowEffect(_native, (int)options.Effect));
        if (options.Position is { } position) Check(AppleNative.WindowPosition(_native, position.X, position.Y));
        if (options.SizeConstraints is { } constraints) SetConstraintsOnUi(constraints);
    }

    public ValueTask SetClientSizeAsync(LogicalSize size)
    {
        ValidateSize(size);
        return MutateWindow(() => AppleNative.WindowClientSize(_native, size.Width, size.Height), WindowEventKind.GeometryChanged);
    }
    public ValueTask SetPositionAsync(PhysicalPoint position) =>
        MutateWindow(() => AppleNative.WindowPosition(_native, position.X, position.Y), WindowEventKind.GeometryChanged);
    public ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints) => new(_backend.Dispatcher.InvokeAsync(() =>
    {
        EnsureOpen(); SetConstraintsOnUi(constraints); PublishWindowChange(WindowEventKind.GeometryChanged); return true;
    }).AsTask());
    private void SetConstraintsOnUi(WindowSizeConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        if (constraints.Minimum is { } minimum) ValidateSize(minimum);
        if (constraints.Maximum is { } maximum) ValidateSize(maximum);
        if (constraints.Minimum is { } min && constraints.Maximum is { } max && (min.Width > max.Width || min.Height > max.Height))
            throw new ArgumentException("The maximum client size must not be smaller than the minimum.", nameof(constraints));
        Check(AppleNative.WindowConstraints(_native, constraints.Minimum?.Width ?? 0, constraints.Minimum?.Height ?? 0,
            constraints.Maximum?.Width ?? 0, constraints.Maximum?.Height ?? 0));
    }

    public async ValueTask SetStateAsync(WindowState state)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        var completion = await _backend.Dispatcher.InvokeAsync(() =>
        {
            EnsureOpen();
            if (state == WindowState.Fullscreen)
            {
                var execution = UiExecutionContext.Capture();
                var current = SnapshotOnUi();
                execution.Validate(); EnsureOpen();
                if (current.State != WindowState.Fullscreen && (!current.Enabled || current.Focusable != true))
                    throw new NotSupportedException("AppKit cannot enter fullscreen for a disabled or nonfocusable window without activation.");
            }
            var pending = stateTransition.Begin(state);
            try
            {
                Check(AppleNative.WindowState(_native, (int)state));
                PublishWindowChange(WindowEventKind.StateChanged);
            }
            catch (Exception error) { stateTransition.Fail(error); }
            return pending;
        }).ConfigureAwait(false);
        await completion.ConfigureAwait(false);
    }

    public ValueTask SetVisibleAsync(bool visible) => MutateWindow(() => AppleNative.WindowVisible(_native, visible ? 1 : 0), WindowEventKind.VisibilityChanged);
    public ValueTask SetDecorationsAsync(bool decorated) => MutateWindow(() => AppleNative.WindowDecorated(_native, decorated ? 1 : 0), WindowEventKind.GeometryChanged);
    public ValueTask SetResizableAsync(bool resizable) => MutateWindow(() => AppleNative.WindowResizable(_native, resizable ? 1 : 0), WindowEventKind.GeometryChanged);
    public ValueTask SetAlwaysOnTopAsync(bool alwaysOnTop) => MutateWindow(() => AppleNative.WindowTopmost(_native, alwaysOnTop ? 1 : 0), WindowEventKind.StateChanged);
    public ValueTask SetEnabledAsync(bool enabled) => MutateWindow(() => AppleNative.WindowEnabled(_native, enabled ? 1 : 0), WindowEventKind.StateChanged);
    public ValueTask SetFocusableAsync(bool focusable) => MutateWindow(() => AppleNative.WindowFocusable(_native, focusable ? 1 : 0), WindowEventKind.StateChanged);
    public ValueTask CenterAsync() => MutateWindow(() => AppleNative.WindowCenter(_native), WindowEventKind.GeometryChanged);
    public ValueTask SetEffectsAsync(WindowEffect effect)
    {
        if (effect is not WindowEffect.None and not WindowEffect.Blur)
            throw new NotSupportedException("AppKit supports the Blur effect; Acrylic and Mica are unavailable.");
        return MutateWindow(() => AppleNative.WindowEffect(_native, (int)effect), WindowEventKind.StateChanged);
    }

    private ValueTask MutateWindow(Func<int> mutation, WindowEventKind kind) => new(_backend.Dispatcher.InvokeAsync(() =>
    {
        EnsureOpen(); Check(mutation()); PublishWindowChange(kind); return true;
    }).AsTask());

    private void PublishWindowChange(WindowEventKind kind)
    {
        if (_native == 0) return;
        ObservePendingFocusOnUi();
        var snapshot = SnapshotOnUi();
        var previous = previousSnapshot;
        previousSnapshot = snapshot;
        _callbacks.WindowChanged?.Invoke(new WindowEvent(kind, snapshot));
        if (previous is not null && previous.State != snapshot.State && kind != WindowEventKind.StateChanged)
            _callbacks.WindowChanged?.Invoke(new WindowEvent(WindowEventKind.StateChanged, snapshot));
        if (stateTransition.Observe(snapshot.State)) return;
        if (stateTransition.Pending && kind == WindowEventKind.StateChanged && snapshot.State != WindowState.Fullscreen && stateTransition.Desired != WindowState.Fullscreen)
        {
            // Exiting native fullscreen may restore the previous zoom state.
            // Apply the requested final state only after AppKit's exit event.
            Check(AppleNative.WindowState(_native, (int)stateTransition.Desired));
            var final = SnapshotOnUi();
            stateTransition.Observe(final.State);
        }
    }

    internal ValueTask<WebViewSnapshot> GetWebViewSnapshotAsync() => _backend.Dispatcher.InvokeAsync(() =>
    {
        EnsureOpen(); Check(AppleNative.WebViewSnapshot(_native, out var native));
        return new WebViewSnapshot(_committed, native.Loading != 0, native.CanGoBack != 0, native.CanGoForward != 0, native.Zoom, null);
    });
    public ValueTask ReloadAsync() => Mutate(() => AppleNative.WebViewHistory(_native, 0));
    public ValueTask StopAsync() => Mutate(() => AppleNative.WebViewHistory(_native, 1));
    public ValueTask GoBackAsync() => Mutate(() => AppleNative.WebViewHistory(_native, 2));
    public ValueTask GoForwardAsync() => Mutate(() => AppleNative.WebViewHistory(_native, 3));
    public ValueTask SetZoomAsync(double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0) throw new ArgumentOutOfRangeException(nameof(factor));
        return Mutate(() => AppleNative.WebViewZoom(_native, factor));
    }
    public ValueTask SetDevToolsAsync(bool open) => throw new NotSupportedException("WKWebView has no public API to open or close its inspector.");
    private static void Check(int success)
    {
        if (success == 0) throw new InvalidOperationException("The AppKit operation failed.");
    }
    private static void ValidateSize(LogicalSize size)
    {
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(size));
    }
}
