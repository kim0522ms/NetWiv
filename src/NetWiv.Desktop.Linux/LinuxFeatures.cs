using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow
{
    private bool inspectorOpen;
    private static bool IsWayland => Native.Utf8(FeatureNative.g_type_name_from_instance(FeatureNative.gdk_display_get_default())) == "GdkWaylandDisplay";
    WindowCapabilities IWindowFeaturesHost.Capabilities => WindowCapabilities.Minimize | WindowCapabilities.Maximize | WindowCapabilities.Fullscreen
        | WindowCapabilities.SizeConstraints | WindowCapabilities.Decorations | WindowCapabilities.Resizable | WindowCapabilities.Enabled | WindowCapabilities.Visibility
        | WindowCapabilities.Focus | (_owner.SupportsWindowFocusPolicy ? WindowCapabilities.Focusable : 0)
        | (IsWayland ? 0 : WindowCapabilities.Position | WindowCapabilities.AlwaysOnTop);
    WebViewCapabilities IWebViewFeaturesHost.Capabilities => WebViewCapabilities.History | WebViewCapabilities.Zoom
        | (_options.DevTools ? WebViewCapabilities.DevTools | WebViewCapabilities.CloseDevTools : 0)
        | WebViewCapabilities.ChildViews | WebViewCapabilities.Reparent | WebViewCapabilities.EphemeralProfiles | WebViewCapabilities.PersistentProfiles;
    ValueTask<WindowSnapshot> IWindowFeaturesHost.GetSnapshotAsync() => _owner.Dispatcher.InvokeAsync(() => { EnsureLive(); return Snapshot(); });
    ValueTask<WebViewSnapshot> IWebViewFeaturesHost.GetSnapshotAsync() => _owner.Dispatcher.InvokeAsync(() =>
    {
        EnsureLive();
        Uri.TryCreate(Native.Utf8(Native.webkit_web_view_get_uri(_view)), UriKind.Absolute, out var source);
        return new WebViewSnapshot(source, FeatureNative.webkit_web_view_is_loading(_view) != 0,
            FeatureNative.webkit_web_view_can_go_back(_view) != 0, FeatureNative.webkit_web_view_can_go_forward(_view) != 0,
            FeatureNative.webkit_web_view_get_zoom_level(_view), inspectorOpen);
    });
    private void EnsureLive() => ObjectDisposedException.ThrowIf(_closed, this);
    public ValueTask SetClientSizeAsync(LogicalSize size) => SetBoundsAsync(Round(size.Width), Round(size.Height));
    public ValueTask SetPositionAsync(PhysicalPoint position) => Mutate(() =>
    {
        if (IsWayland) throw new NotSupportedException("Wayland does not expose global window positioning.");
        MovePhysical(position);
    });
    public ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints) => Mutate(() => Constraints(constraints));
    public ValueTask SetStateAsync(WindowState state) => Mutate(() => ApplyState(state));
    public ValueTask SetVisibleAsync(bool visible) => Mutate(() => { if (visible) FeatureNative.gtk_widget_show(_window); else Native.gtk_widget_hide(_window); });
    public ValueTask SetDecorationsAsync(bool decorated) => Mutate(() => FeatureNative.gtk_window_set_decorated(_window, decorated ? 1 : 0));
    public ValueTask SetResizableAsync(bool resizable) => Mutate(() => FeatureNative.gtk_window_set_resizable(_window, resizable ? 1 : 0));
    public ValueTask SetAlwaysOnTopAsync(bool alwaysOnTop) => Mutate(() =>
    {
        if (IsWayland) throw new NotSupportedException("Wayland has no portable always-on-top request.");
        FeatureNative.gtk_window_set_keep_above(_window, alwaysOnTop ? 1 : 0);
    });
    public ValueTask SetEnabledAsync(bool enabled) => Mutate(() => FeatureNative.gtk_widget_set_sensitive(_window, enabled ? 1 : 0));
    public ValueTask CenterAsync() => Mutate(() =>
    {
        if (IsWayland) throw new NotSupportedException("Wayland assigns global window positions.");
        FeatureNative.gtk_window_set_position(_window, 1);
    });
    public ValueTask SetEffectsAsync(WindowEffect effect) => Mutate(() =>
    {
        if (effect != WindowEffect.None) throw new NotSupportedException("Linux compositors do not expose a portable desktop backdrop effect.");
    });
    public ValueTask ReloadAsync() => Mutate(() => FeatureNative.webkit_web_view_reload(_view));
    public ValueTask StopAsync() => Mutate(() =>
    {
        Native.webkit_web_view_stop_loading(_view);
        CancelResources();
    });
    public ValueTask GoBackAsync() => Mutate(() => FeatureNative.webkit_web_view_go_back(_view));
    public ValueTask GoForwardAsync() => Mutate(() => FeatureNative.webkit_web_view_go_forward(_view));
    public ValueTask SetZoomAsync(double factor)
    {
        if (!double.IsFinite(factor) || factor <= 0) throw new ArgumentOutOfRangeException(nameof(factor));
        return Mutate(() => FeatureNative.webkit_web_view_set_zoom_level(_view, factor));
    }
    public ValueTask SetDevToolsAsync(bool open) => Mutate(() =>
    {
        if (!_options.DevTools) throw new NotSupportedException("Developer tools were disabled when this WebView was created.");
        var inspector = FeatureNative.webkit_web_view_get_inspector(_view);
        if (open) FeatureNative.webkit_web_inspector_show(inspector); else FeatureNative.webkit_web_inspector_close(inspector);
    });
    private unsafe void InitializeWindowFeatures(WindowOptions options)
    {
        FeatureNative.gtk_window_set_decorated(_window, options.Decorated ? 1 : 0);
        FeatureNative.gtk_window_set_resizable(_window, options.Resizable ? 1 : 0);
        FeatureNative.gtk_widget_set_sensitive(_window, options.Enabled ? 1 : 0);
        if (options.Position is { } position)
        {
            if (IsWayland) throw new NotSupportedException("Wayland does not expose global window positioning.");
            MovePhysical(position);
        }
        if (options.AlwaysOnTop)
        {
            if (IsWayland) throw new NotSupportedException("Wayland has no portable always-on-top request.");
            FeatureNative.gtk_window_set_keep_above(_window, 1);
        }
        if (options.Effect != WindowEffect.None) throw new NotSupportedException("Linux compositor backdrop effects are not portable.");
        if (options.SizeConstraints is { } constraints) Constraints(constraints);
        ApplyState(options.State);
        Signal(_window, "configure-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&GeometryChanged);
        Signal(_window, "window-state-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&StateChanged);
        Signal(_window, "focus-in-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&FocusChanged);
        Signal(_window, "focus-out-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&FocusChanged);
        Signal(_window, "notify::scale-factor", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&ScaleChanged);
    }
    private unsafe void InitializeInspectorFeatures()
    {
        var inspector = FeatureNative.webkit_web_view_get_inspector(_view);
        Signal(inspector, "open-window", (nint)(delegate* unmanaged[Cdecl]<nint, nint, int>)&InspectorOpened);
        Signal(inspector, "bring-to-front", (nint)(delegate* unmanaged[Cdecl]<nint, nint, int>)&InspectorOpened);
        Signal(inspector, "closed", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&InspectorClosed);
    }
    private void Constraints(WindowSizeConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        FeatureNative.Geometry geometry = default;
        var hints = 0;
        if (constraints.Minimum is { } minimum) { geometry.MinWidth = Round(minimum.Width); geometry.MinHeight = Round(minimum.Height); hints |= 2; }
        if (constraints.Maximum is { } maximum) { geometry.MaxWidth = Round(maximum.Width); geometry.MaxHeight = Round(maximum.Height); hints |= 4; }
        if ((hints & 6) == 6 && (geometry.MinWidth > geometry.MaxWidth || geometry.MinHeight > geometry.MaxHeight)) throw new ArgumentException("Minimum size exceeds maximum.", nameof(constraints));
        FeatureNative.gtk_window_set_geometry_hints(_window, 0, ref geometry, hints);
    }
    private static int Round(double value)
    {
        if (!double.IsFinite(value) || value <= 0 || value > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(value));
        return checked((int)Math.Round(value, MidpointRounding.AwayFromZero));
    }
    private void MovePhysical(PhysicalPoint position)
    {
        var scale = FeatureNative.gtk_widget_get_scale_factor(_window);
        var logical = DpiCoordinates.ToLogical(position, scale);
        FeatureNative.gtk_window_move(_window, checked((int)Math.Round(logical.X, MidpointRounding.AwayFromZero)), checked((int)Math.Round(logical.Y, MidpointRounding.AwayFromZero)));
    }
    private void ApplyState(WindowState state)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        if (state != WindowState.Fullscreen) FeatureNative.gtk_window_unfullscreen(_window);
        if (state != WindowState.Maximized) FeatureNative.gtk_window_unmaximize(_window);
        if (state != WindowState.Minimized) FeatureNative.gtk_window_deiconify(_window);
        if (state == WindowState.Fullscreen) FeatureNative.gtk_window_fullscreen(_window);
        else if (state == WindowState.Maximized) FeatureNative.gtk_window_maximize(_window);
        else if (state == WindowState.Minimized) FeatureNative.gtk_window_iconify(_window);
    }
    private WindowSnapshot Snapshot()
    {
        FeatureNative.gtk_window_get_size(_window, out var width, out var height);
        var nativeWindow = FeatureNative.gtk_widget_get_window(_window);
        var state = nativeWindow == 0 ? 0 : FeatureNative.gdk_window_get_state(nativeWindow);
        FeatureNative.Rectangle outer = new() { Width = width, Height = height };
        if (nativeWindow != 0) FeatureNative.gdk_window_get_frame_extents(nativeWindow, out outer);
        PhysicalPoint? position = null;
        if (!IsWayland)
        {
            FeatureNative.gtk_window_get_position(_window, out var x, out var y);
            position = DpiCoordinates.ToPhysical(new LogicalPoint(x, y), FeatureNative.gtk_widget_get_scale_factor(_window));
        }
        return new WindowSnapshot(position, new(outer.Width, outer.Height), new(width, height), FeatureNative.gtk_widget_get_scale_factor(_window),
            (state & 16) != 0 ? WindowState.Fullscreen : (state & 4) != 0 ? WindowState.Maximized : (state & 2) != 0 ? WindowState.Minimized : WindowState.Normal,
            FeatureNative.gtk_widget_get_visible(_window) != 0, FeatureNative.gtk_window_is_active(_window) != 0,
            FeatureNative.gtk_window_get_decorated(_window) != 0, FeatureNative.gtk_window_get_resizable(_window) != 0, (state & 32) != 0, FeatureNative.gtk_widget_get_sensitive(_window) != 0)
            { Focusable = _owner.SupportsWindowFocusPolicy ? FocusNative.gtk_window_get_accept_focus(_window) != 0 : null };
    }
    private static void NotifyWindow(nint data, WindowEventKind kind)
    {
        var host = Target(data);
        try
        {
            if (!host._closed) host._owner.Dispatcher.PostSystem(() => { if (!host._closed) host._callbacks.WindowChanged?.Invoke(new WindowEvent(kind, host.Snapshot())); });
        }
        catch (Exception error) { host._owner.Fail(error); }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GeometryChanged(nint window, nint ev, nint data) { using var scope = UiExecutionContext.Suppress(); NotifyWindow(data, WindowEventKind.GeometryChanged); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StateChanged(nint window, nint ev, nint data) { using var scope = UiExecutionContext.Suppress(); NotifyWindow(data, WindowEventKind.StateChanged); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FocusChanged(nint window, nint ev, nint data) { using var scope = UiExecutionContext.Suppress(); NotifyWindow(data, WindowEventKind.FocusChanged); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ScaleChanged(nint window, nint spec, nint data) { using var scope = UiExecutionContext.Suppress(); NotifyWindow(data, WindowEventKind.ScaleChanged); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InspectorOpened(nint inspector, nint data) { using var scope = UiExecutionContext.Suppress(); Target(data).inspectorOpen = true; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void InspectorClosed(nint inspector, nint data) { using var scope = UiExecutionContext.Suppress(); Target(data).inspectorOpen = false; }
}

internal static partial class FeatureNative
{
    private const string Gtk = "libgtk-3.so.0", WebKit = "libwebkit2gtk-4.1.so.0", Gdk = "libgdk-3.so.0";
    [StructLayout(LayoutKind.Sequential)] internal struct Rectangle { internal int X, Y, Width, Height; }
    [StructLayout(LayoutKind.Sequential)] internal struct Geometry { internal int MinWidth, MinHeight, MaxWidth, MaxHeight, BaseWidth, BaseHeight, WidthIncrement, HeightIncrement; internal double MinAspect, MaxAspect; internal int Gravity; }
    [LibraryImport(Gdk)] internal static partial nint gdk_display_get_default();
    [LibraryImport("libgobject-2.0.so.0")] internal static partial nint g_type_name_from_instance(nint value);
    [LibraryImport(Gtk)] internal static partial void gtk_window_get_size(nint window, out int width, out int height);
    [LibraryImport(Gtk)] internal static partial void gtk_window_get_position(nint window, out int x, out int y);
    [LibraryImport(Gtk)] internal static partial void gtk_window_move(nint window, int x, int y);
    [LibraryImport(Gtk)] internal static partial void gtk_window_set_position(nint window, int position);
    [LibraryImport(Gtk)] internal static partial void gtk_window_set_geometry_hints(nint window, nint widget, ref Geometry geometry, int hints);
    [LibraryImport(Gtk)] internal static partial void gtk_window_fullscreen(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_window_unfullscreen(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_window_maximize(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_window_unmaximize(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_window_iconify(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_window_deiconify(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_window_set_decorated(nint window, int value);
    [LibraryImport(Gtk)] internal static partial void gtk_window_set_resizable(nint window, int value);
    [LibraryImport(Gtk)] internal static partial void gtk_window_set_keep_above(nint window, int value);
    [LibraryImport(Gtk)] internal static partial int gtk_window_get_decorated(nint window);
    [LibraryImport(Gtk)] internal static partial int gtk_window_get_resizable(nint window);
    [LibraryImport(Gtk)] internal static partial int gtk_window_is_active(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_sensitive(nint widget, int value);
    [LibraryImport(Gtk)] internal static partial int gtk_widget_get_sensitive(nint widget);
    [LibraryImport(Gtk)] internal static partial int gtk_widget_get_visible(nint widget);
    [LibraryImport(Gtk)] internal static partial int gtk_widget_get_scale_factor(nint widget);
    [LibraryImport(Gtk)] internal static partial nint gtk_widget_get_window(nint widget);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_show(nint widget);
    [LibraryImport(Gdk)] internal static partial uint gdk_window_get_state(nint window);
    [LibraryImport(Gdk)] internal static partial void gdk_window_get_frame_extents(nint window, out Rectangle rect);
    [LibraryImport(WebKit)] internal static partial int webkit_web_view_is_loading(nint view);
    [LibraryImport(WebKit)] internal static partial int webkit_web_view_can_go_back(nint view);
    [LibraryImport(WebKit)] internal static partial int webkit_web_view_can_go_forward(nint view);
    [LibraryImport(WebKit)] internal static partial void webkit_web_view_go_back(nint view);
    [LibraryImport(WebKit)] internal static partial void webkit_web_view_go_forward(nint view);
    [LibraryImport(WebKit)] internal static partial void webkit_web_view_reload(nint view);
    [LibraryImport(WebKit)] internal static partial double webkit_web_view_get_zoom_level(nint view);
    [LibraryImport(WebKit)] internal static partial void webkit_web_view_set_zoom_level(nint view, double zoom);
    [LibraryImport(WebKit)] internal static partial nint webkit_web_view_get_inspector(nint view);
    [LibraryImport(WebKit)] internal static partial void webkit_web_inspector_show(nint inspector);
    [LibraryImport(WebKit)] internal static partial void webkit_web_inspector_close(nint inspector);
}
