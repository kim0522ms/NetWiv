using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow : IWindowInteractionHost, IWebViewAppearanceHost, IWebViewPrintHost
{
    private CursorIcon cursorIcon;
    private bool cursorVisible = true;
    // GTK's grab belongs to the display, not to an individual native window.
    private static LinuxWindow? pointerGrabOwner;
    private uint gestureButton, gestureTime;
    private int gestureRootX, gestureRootY;
    WindowInteractionCapabilities IWindowInteractionHost.Capabilities => WindowInteractionCapabilities.CursorIcon | WindowInteractionCapabilities.CursorVisibility
        | WindowInteractionCapabilities.HitTest | WindowInteractionCapabilities.MoveDrag | WindowInteractionCapabilities.ResizeDrag | WindowInteractionCapabilities.TitleBar
        | WindowInteractionCapabilities.Owner | (IsWayland ? 0 : WindowInteractionCapabilities.CursorPosition | WindowInteractionCapabilities.CursorGrab | WindowInteractionCapabilities.Attention | WindowInteractionCapabilities.Workspaces);
    WebViewAppearanceCapabilities IWebViewAppearanceHost.Capabilities => WebViewAppearanceCapabilities.UserAgent | WebViewAppearanceCapabilities.BackgroundColor;
    WebViewPrintCapabilities IWebViewPrintHost.Capabilities => WebViewPrintCapabilities.SystemDialog;
    public ValueTask SetCursorAsync(CursorIcon icon) => Mutate(() =>
    {
        if (!Enum.IsDefined(icon)) throw new ArgumentOutOfRangeException(nameof(icon));
        cursorIcon = icon; ApplyCursor();
    });
    public ValueTask SetCursorVisibleAsync(bool visible) => Mutate(() => { cursorVisible = visible; ApplyCursor(); });
    private void ApplyCursor()
    {
        var display = FeatureNative.gdk_display_get_default();
        var cursor = !cursorVisible ? InteractionNative.gdk_cursor_new_for_display(display, -2) : cursorIcon == CursorIcon.Default ? 0 : InteractionNative.gdk_cursor_new_from_name(display, cursorIcon switch
        {
            CursorIcon.Pointer => "pointer", CursorIcon.Text => "text", CursorIcon.Crosshair => "crosshair", CursorIcon.Move => "move", CursorIcon.Wait => "wait", CursorIcon.Help => "help",
            CursorIcon.NotAllowed => "not-allowed", CursorIcon.ResizeHorizontal => "ew-resize", CursorIcon.ResizeVertical => "ns-resize", CursorIcon.ResizeNorthWestSouthEast => "nwse-resize",
            CursorIcon.ResizeNorthEastSouthWest => "nesw-resize", CursorIcon.Grab => "grab", CursorIcon.Grabbing => "grabbing", _ => "default"
        });
        try
        {
            var window = FeatureNative.gtk_widget_get_window(_window); if (window != 0) InteractionNative.gdk_window_set_cursor(window, cursor);
            var view = FeatureNative.gtk_widget_get_window(_view); if (view != 0) InteractionNative.gdk_window_set_cursor(view, cursor);
            foreach (var child in _children) { var native = FeatureNative.gtk_widget_get_window(child._view); if (native != 0) InteractionNative.gdk_window_set_cursor(native, cursor); }
        }
        finally { if (cursor != 0) Native.g_object_unref(cursor); }
    }
    public ValueTask SetCursorPositionAsync(PhysicalPoint position) => Mutate(() =>
    {
        if (IsWayland) throw new NotSupportedException("Wayland does not permit applications to warp the pointer.");
        var window = RequireGdkWindow();
        var scale = FeatureNative.gtk_widget_get_scale_factor(_window);
        var logical = DpiCoordinates.ToLogical(position, scale);
        InteractionNative.gdk_window_get_root_coords(window, (int)Math.Round(logical.X, MidpointRounding.AwayFromZero), (int)Math.Round(logical.Y, MidpointRounding.AwayFromZero), out var x, out var y);
        InteractionNative.gdk_device_warp(PointerDevice(), InteractionNative.gtk_widget_get_screen(_window), x, y);
    });
    public ValueTask SetCursorGrabAsync(CursorGrabMode mode) => Mutate(() =>
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (mode == CursorGrabMode.Locked || (IsWayland && mode != CursorGrabMode.None)) throw new NotSupportedException("GTK3 exposes X11 pointer confinement, not native Wayland confinement or relative pointer lock.");
        if (mode == CursorGrabMode.None) { ReleasePointerGrab(); return; }
        if (pointerGrabOwner is { } other && other != this) throw new InvalidOperationException("Another NetWiv window owns the pointer confinement.");
        var window = RequireGdkWindow();
        if (InteractionNative.gdk_pointer_grab(window, 0, (1 << 2) | (1 << 8) | (1 << 9), window, 0, 0) != 0) throw new InvalidOperationException("The pointer could not be confined.");
        pointerGrabOwner = this;
    });
    private void ReleasePointerGrab()
    {
        if (!ReferenceEquals(pointerGrabOwner, this)) return;
        pointerGrabOwner = null;
        InteractionNative.gdk_pointer_ungrab(0);
    }
    public ValueTask SetHitTestVisibleAsync(bool visible) => Mutate(() =>
    {
        var region = visible ? 0 : InteractionNative.cairo_region_create();
        try { InteractionNative.gdk_window_input_shape_combine_region(RequireGdkWindow(), region, 0, 0); }
        finally { if (region != 0) InteractionNative.cairo_region_destroy(region); }
    });
    public ValueTask BeginMoveDragAsync() => Mutate(() =>
    {
        ValidateGesture(); InteractionNative.gtk_window_begin_move_drag(_window, (int)gestureButton, gestureRootX, gestureRootY, gestureTime);
    });
    public ValueTask BeginResizeDragAsync(ResizeEdge edge) => Mutate(() =>
    {
        if (!Enum.IsDefined(edge)) throw new ArgumentOutOfRangeException(nameof(edge));
        ValidateGesture();
        var native = edge switch { ResizeEdge.TopLeft => 0, ResizeEdge.Top => 1, ResizeEdge.TopRight => 2, ResizeEdge.Left => 3, ResizeEdge.Right => 4, ResizeEdge.BottomLeft => 5, ResizeEdge.Bottom => 6, _ => 7 };
        InteractionNative.gtk_window_begin_resize_drag(_window, native, (int)gestureButton, gestureRootX, gestureRootY, gestureTime);
    });
    private void ValidateGesture()
    {
        InteractionNative.gdk_window_get_device_position(RequireGdkWindow(), PointerDevice(), out _, out _, out var state);
        if (gestureButton is < 1 or > 5 || (state & (1u << ((int)gestureButton + 7))) == 0) throw new InvalidOperationException("A live native pointer press is required for window dragging.");
    }
    public ValueTask SetAttentionAsync(UserAttentionKind kind, bool requested) => Mutate(() =>
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        if (IsWayland) throw new NotSupportedException("GTK3 has no portable native Wayland urgency request.");
        InteractionNative.gtk_window_set_urgency_hint(_window, requested ? 1 : 0);
    });
    public ValueTask SetTaskbarProgressAsync(TaskbarProgress progress) => throw new NotSupportedException("Linux has no portable taskbar progress protocol tied to a GtkWindow.");
    public ValueTask SetBadgeAsync(string? text) => throw new NotSupportedException("Linux has no portable GtkWindow badge API.");
    public ValueTask SetVisibleOnAllWorkspacesAsync(bool visible) => Mutate(() =>
    {
        if (IsWayland) throw new NotSupportedException("Wayland compositors own workspace assignment.");
        if (visible) InteractionNative.gtk_window_stick(_window); else InteractionNative.gtk_window_unstick(_window);
    });
    public ValueTask SetTitleBarStyleAsync(WindowTitleBarStyle style) => Mutate(() =>
    {
        if (style == WindowTitleBarStyle.Overlay) throw new NotSupportedException("GTK3 does not expose a portable overlay title bar for WebKit windows.");
        if (!Enum.IsDefined(style)) throw new ArgumentOutOfRangeException(nameof(style));
        FeatureNative.gtk_window_set_decorated(_window, style == WindowTitleBarStyle.Default ? 1 : 0);
    });
    public ValueTask SetOwnerAsync(IWindowHost? owner) => Mutate(() =>
    {
        if (owner is not null && (owner is not LinuxWindow target || target._closed || target._owner != _owner || target._parent is not null || target == this))
            throw new ArgumentException("A live top-level GTK owner from this session is required.", nameof(owner));
        InteractionNative.gtk_window_set_transient_for(_window, (owner as LinuxWindow)?._window ?? 0);
    });
    public ValueTask SetUserAgentAsync(string? agent) => Mutate(() => AppearanceNative.webkit_settings_set_user_agent(Native.webkit_web_view_get_settings(_view), agent));
    public ValueTask SetBackgroundColorAsync(RgbaColor color) => Mutate(() => ApplyBackground(color));
    private void ApplyBackground(RgbaColor color)
    {
        var native = new AppearanceNative.Color { Red = color.Red / 255d, Green = color.Green / 255d, Blue = color.Blue / 255d, Alpha = color.Alpha / 255d };
        AppearanceNative.webkit_web_view_set_background_color(_view, ref native);
    }
    private nint RequireGdkWindow() => FeatureNative.gtk_widget_get_window(_window) is var value && value != 0 ? value : throw new InvalidOperationException("The window must be realized first.");
    private static nint PointerDevice() => InteractionNative.gdk_seat_get_pointer(InteractionNative.gdk_display_get_default_seat(FeatureNative.gdk_display_get_default()));
    private unsafe void InitializeInteractions()
    {
        foreach (var widget in _parent is null ? new[] { _window, _view } : new[] { _view })
        {
            InteractionNative.gtk_widget_add_events(widget, (1 << 8) | (1 << 9));
            Signal(widget, "button-press-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&PointerPressed);
            Signal(widget, "button-release-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&PointerReleased);
        }
        Signal(_view, "event-after", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&AfterPointerEvent);
        if (_parent is null)
        {
            Signal(_window, "grab-broken-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&PointerGrabBroken);
            Signal(_window, "unmap", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&PointerUnmapped);
            Signal(_window, "unmap-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&PointerUnmapEvent);
            Signal(_window, "focus-out-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&PointerGrabLost);
        }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PointerGrabBroken(nint widget, nint ev, nint data)
    { using var scope = UiExecutionContext.Suppress(); var host = Target(data); if (IsPointerGrabBreak(ev) && ReferenceEquals(pointerGrabOwner, host)) pointerGrabOwner = null; return 0; }
    internal static unsafe bool IsPointerGrabBreak(nint ev) => ((InteractionNative.GrabBroken*)ev)->Keyboard == 0;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void PointerUnmapped(nint widget, nint data)
    { using var scope = UiExecutionContext.Suppress(); Target(data).ReleasePointerGrab(); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PointerUnmapEvent(nint widget, nint ev, nint data)
    { using var scope = UiExecutionContext.Suppress(); if (InteractionNative.gtk_widget_get_mapped(widget) == 0) Target(data).ReleasePointerGrab(); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PointerGrabLost(nint widget, nint ev, nint data)
    { using var scope = UiExecutionContext.Suppress(); Target(data).ReleasePointerGrab(); return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PointerPressed(nint widget, nint ev, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        if (InteractionNative.gdk_event_get_button(ev, out var button) != 0 && InteractionNative.gdk_event_get_root_coords(ev, out var x, out var y) != 0)
        { host.gestureButton = button; host.gestureTime = InteractionNative.gdk_event_get_time(ev); host.gestureRootX = (int)x; host.gestureRootY = (int)y; }
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int PointerReleased(nint widget, nint ev, nint data) { using var scope = UiExecutionContext.Suppress(); Target(data).gestureButton = 0; return 0; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void AfterPointerEvent(nint widget, nint ev, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try { if (!host._closed && (!host.cursorVisible || host.cursorIcon != CursorIcon.Default)) host.ApplyCursor(); }
        catch (Exception error) { host._owner.Fail(error); }
    }
}
internal static partial class AppearanceNative
{
    [StructLayout(LayoutKind.Sequential)] internal struct Color { internal double Red, Green, Blue, Alpha; }
    [LibraryImport("libwebkit2gtk-4.1.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial void webkit_settings_set_user_agent(nint settings, string? agent);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] internal static partial void webkit_web_view_set_background_color(nint view, ref Color color);
}
internal static partial class InteractionNative
{
    [StructLayout(LayoutKind.Sequential)] internal struct GrabBroken { internal int Type; internal nint Window; internal sbyte SendEvent; internal int Keyboard, Implicit; internal nint GrabWindow; }
    private const string Gtk = "libgtk-3.so.0", Gdk = "libgdk-3.so.0";
    [LibraryImport(Gdk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gdk_cursor_new_from_name(nint display, string name);
    [LibraryImport(Gdk)] internal static partial nint gdk_cursor_new_for_display(nint display, int cursorType);
    [LibraryImport(Gdk)] internal static partial void gdk_window_set_cursor(nint window, nint cursor);
    [LibraryImport(Gdk)] internal static partial nint gdk_display_get_default_seat(nint display);
    [LibraryImport(Gdk)] internal static partial nint gdk_seat_get_pointer(nint seat);
    [LibraryImport(Gdk)] internal static partial void gdk_device_warp(nint device, nint screen, int x, int y);
    [LibraryImport(Gdk)] internal static partial void gdk_window_get_root_coords(nint window, int x, int y, out int rootX, out int rootY);
    [LibraryImport(Gdk)] internal static partial int gdk_pointer_grab(nint window, int owner, int events, nint confine, nint cursor, uint time);
    [LibraryImport(Gdk)] internal static partial void gdk_pointer_ungrab(uint time);
    [LibraryImport(Gdk)] internal static partial void gdk_window_input_shape_combine_region(nint window, nint region, int x, int y);
    [LibraryImport(Gdk)] internal static partial nint gdk_window_get_device_position(nint window, nint device, out int x, out int y, out uint state);
    [LibraryImport(Gdk)] internal static partial int gdk_event_get_button(nint ev, out uint button);
    [LibraryImport(Gdk)] internal static partial int gdk_event_get_root_coords(nint ev, out double x, out double y);
    [LibraryImport(Gdk)] internal static partial uint gdk_event_get_time(nint ev);
    [LibraryImport(Gtk)] internal static partial nint gtk_widget_get_screen(nint widget);
    [LibraryImport(Gtk)] internal static partial int gtk_widget_get_mapped(nint widget);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_add_events(nint widget, int events);
    [LibraryImport(Gtk)] internal static partial void gtk_window_begin_move_drag(nint window, int button, int x, int y, uint time);
    [LibraryImport(Gtk)] internal static partial void gtk_window_begin_resize_drag(nint window, int edge, int button, int x, int y, uint time);
    [LibraryImport(Gtk)] internal static partial void gtk_window_set_urgency_hint(nint window, int value);
    [LibraryImport(Gtk)] internal static partial void gtk_window_stick(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_window_unstick(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_window_set_transient_for(nint window, nint parent);
    [LibraryImport("libcairo.so.2")] internal static partial nint cairo_region_create();
    [LibraryImport("libcairo.so.2")] internal static partial void cairo_region_destroy(nint region);
}
