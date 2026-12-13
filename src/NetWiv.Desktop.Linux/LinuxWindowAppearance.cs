using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow
{
    private nint overlayBar, overlayMaximize;
    private bool blurVisual, blurActive;

    private unsafe void SetTitleBar(WindowTitleBarStyle style)
    {
        if (!Enum.IsDefined(style)) throw new ArgumentOutOfRangeException(nameof(style));
        if (style == WindowTitleBarStyle.Overlay && overlayBar == 0)
        {
            overlayBar = AppearanceGtk.gtk_header_bar_new();
            ChildNative.gtk_widget_set_valign(overlayBar, 1);
            ChildNative.gtk_overlay_add_overlay(_container, overlayBar);
            // A header packed inside the content does not receive window-manager controls.
            // Use GTK icon buttons so the original content keeps the full client bounds.
            AddControl("window-close-symbolic", "Close", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OverlayClose);
            overlayMaximize = AddControl("window-maximize-symbolic", "Maximize or restore", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OverlayMaximize);
            AddControl("window-minimize-symbolic", "Minimize", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&OverlayMinimize);
            InteractionNative.gtk_widget_add_events(overlayBar, 1 << 8);
            Signal(overlayBar, "button-press-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OverlayDrag);
            Signal(_window, "notify::resizable", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&RefreshOverlay);
            AppearanceGtk.g_object_bind_property(_window, "title", overlayBar, "title", 2); // G_BINDING_SYNC_CREATE
            FeatureNative.gtk_widget_set_sensitive(overlayMaximize, FeatureNative.gtk_window_get_resizable(_window));
        }
        if (overlayBar != 0)
        {
            if (style == WindowTitleBarStyle.Overlay)
            {
                RaiseOverlay();
                FeatureNative.gtk_widget_show(overlayBar);
            }
            else Native.gtk_widget_hide(overlayBar);
        }
        FeatureNative.gtk_window_set_decorated(_window, style == WindowTitleBarStyle.Default ? 1 : 0);
    }

    private nint AddControl(string icon, string title, nint handler)
    {
        var button = AppearanceGtk.gtk_button_new_from_icon_name(icon, 1);
        AppearanceGtk.gtk_widget_set_tooltip_text(button, title);
        AppearanceGtk.gtk_header_bar_pack_end(overlayBar, button);
        Signal(button, "clicked", handler);
        FeatureNative.gtk_widget_show(button);
        return button;
    }

    private void RaiseOverlay()
    {
        if (overlayBar != 0) AppearanceGtk.gtk_overlay_reorder_overlay(_container, overlayBar, -1);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void RefreshOverlay(nint widget, nint property, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        FeatureNative.gtk_widget_set_sensitive(Target(data).overlayMaximize, FeatureNative.gtk_window_get_resizable(widget));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OverlayClose(nint button, nint data)
    { using var scope = UiExecutionContext.Suppress(); AppearanceGtk.gtk_window_close(Target(data)._window); }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OverlayMinimize(nint button, nint data)
    { using var scope = UiExecutionContext.Suppress(); FeatureNative.gtk_window_iconify(Target(data)._window); }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OverlayMaximize(nint button, nint data)
    { using var scope = UiExecutionContext.Suppress(); Target(data).ToggleMaximized(); }

    private void ToggleMaximized()
    {
        if (FeatureNative.gtk_window_get_resizable(_window) == 0) return;
        if (AppearanceGtk.gtk_window_is_maximized(_window) != 0) FeatureNative.gtk_window_unmaximize(_window);
        else FeatureNative.gtk_window_maximize(_window);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OverlayDrag(nint widget, nint ev, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        if (InteractionNative.gdk_event_get_button(ev, out var button) == 0 || button != 1 ||
            InteractionNative.gdk_event_get_root_coords(ev, out var x, out var y) == 0) return 0;
        var host = Target(data);
        if (AppearanceGtk.gdk_event_get_event_type(ev) == 5) host.ToggleMaximized(); // GDK_2BUTTON_PRESS
        else InteractionNative.gtk_window_begin_move_drag(host._window, 1, (int)x, (int)y, InteractionNative.gdk_event_get_time(ev));
        return 1;
    }

    private static nint BlurAtom => AppearanceGtk.gdk_atom_intern("_KDE_NET_WM_BLUR_BEHIND_REGION", 0);

    private bool SupportsBlur()
    {
        if (IsWayland || _window == 0 || !blurVisual) return false;
        var screen = InteractionNative.gtk_widget_get_screen(_window);
        if (AppearanceGtk.gdk_screen_is_composited(screen) == 0) return false;
        var root = AppearanceGtk.gdk_screen_get_root_window(screen);
        var present = AppearanceGtk.gdk_property_get(root, BlurAtom, 0, 0, 4, 0, out _, out _, out _, out var data);
        if (data != 0) Native.g_free(data);
        return present != 0;
    }

    private void InitializeBlur(WindowEffect effect)
    {
        if (!IsWayland)
        {
            var visual = AppearanceGtk.gdk_screen_get_rgba_visual(InteractionNative.gtk_widget_get_screen(_window));
            if (visual != 0)
            {
                blurVisual = true;
                if (SupportsBlur()) AppearanceGtk.gtk_widget_set_visual(_window, visual);
                else blurVisual = false;
            }
        }
        ApplyEffect(effect);
    }

    private void ApplyEffect(WindowEffect effect)
    {
        if (effect == WindowEffect.None && !blurActive) return;
        if (effect != WindowEffect.None && (effect != WindowEffect.Blur || !SupportsBlur()))
            throw new NotSupportedException("Blur requires an X11 compositor advertising the KDE blur region and an RGBA visual.");
        if (FeatureNative.gtk_widget_get_window(_window) == 0) AppearanceGtk.gtk_widget_realize(_window);
        var window = RequireGdkWindow();
        blurActive = effect == WindowEffect.Blur;
        AppearanceGtk.gtk_widget_set_app_paintable(_window, blurActive ? 1 : 0);
        // An empty CARDINAL list requests the full client area.
        if (blurActive) AppearanceGtk.gdk_property_change(window, BlurAtom, AppearanceGtk.gdk_atom_intern("CARDINAL", 0), 32, 0, 0, 0);
        else AppearanceGtk.gdk_property_delete(window, BlurAtom);
        AppearanceGtk.gtk_widget_queue_draw(_window);
    }
}

internal static partial class AppearanceGtk
{
    private const string Gtk = "libgtk-3.so.0", Gdk = "libgdk-3.so.0";
    [LibraryImport(Gtk)] internal static partial nint gtk_header_bar_new();
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_button_new_from_icon_name(string icon, int size);
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_widget_set_tooltip_text(nint widget, string text);
    [LibraryImport(Gtk)] internal static partial void gtk_header_bar_pack_end(nint bar, nint button);
    [LibraryImport(Gtk)] internal static partial void gtk_overlay_reorder_overlay(nint container, nint widget, int index);
    [LibraryImport(Gtk)] internal static partial void gtk_window_close(nint window);
    [LibraryImport(Gtk)] internal static partial int gtk_window_is_maximized(nint window);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_visual(nint widget, nint visual);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_app_paintable(nint widget, int value);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_realize(nint widget);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_queue_draw(nint widget);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint g_object_bind_property(nint source, string sourceName, nint target, string targetName, int flags);
    [LibraryImport(Gdk)] internal static partial int gdk_event_get_event_type(nint ev);
    [LibraryImport(Gdk)] internal static partial int gdk_screen_is_composited(nint screen);
    [LibraryImport(Gdk)] internal static partial nint gdk_screen_get_rgba_visual(nint screen);
    [LibraryImport(Gdk)] internal static partial nint gdk_screen_get_root_window(nint screen);
    [LibraryImport(Gdk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gdk_atom_intern(string atom, int onlyIfExists);
    [LibraryImport(Gdk)] internal static partial int gdk_property_get(nint window, nint property, nint type, nuint offset,
        nuint length, int delete, out nint actualType, out int format, out int size, out nint data);
    [LibraryImport(Gdk)] internal static partial void gdk_property_change(nint window, nint property, nint type,
        int format, int mode, nint data, int count);
    [LibraryImport(Gdk)] internal static partial void gdk_property_delete(nint window, nint property);
}
