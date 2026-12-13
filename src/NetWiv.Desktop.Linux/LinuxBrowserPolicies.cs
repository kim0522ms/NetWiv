using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow
{
    private unsafe void ApplyBrowserPolicies(WebViewOptions options)
    {
        if (options.JavaScriptEnabled is bool enabled)
            WebPolicyNative.webkit_settings_set_enable_javascript_markup(Native.webkit_web_view_get_settings(_view), enabled ? 1 : 0);
        if (options.ZoomHotkeysEnabled is not null)
            Signal(_view, "key-press-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&ZoomKey);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ZoomKey(nint view, nint ev, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        try
        {
            if (WebPolicyNative.gdk_event_get_state(ev, out var modifiers) == 0 || (modifiers & 0x0c) != 4 ||
                WebPolicyNative.gdk_event_get_keyval(ev, out var key) == 0) return 0;
            int step = key switch
            {
                0x30 or 0xffb0 => 0,
                0x2b or 0x3d or 0xffab => 1,
                0x2d or 0xffad => -1,
                _ => 2
            };
            if (step == 2) return 0;
            if (Target(data)._options.ZoomHotkeysEnabled == true)
            {
                var zoom = FeatureNative.webkit_web_view_get_zoom_level(view);
                FeatureNative.webkit_web_view_set_zoom_level(view, step == 0 ? 1 : Math.Clamp(zoom * Math.Pow(1.1, step), .25, 5));
            }
            return 1;
        }
        catch { return 0; }
    }
}

internal static partial class WebPolicyNative
{
    [LibraryImport("libwebkit2gtk-4.1.so.0")] internal static partial void webkit_settings_set_enable_javascript_markup(nint settings, int enabled);
    [LibraryImport("libgdk-3.so.0")] internal static partial int gdk_event_get_state(nint ev, out uint modifiers);
    [LibraryImport("libgdk-3.so.0")] internal static partial int gdk_event_get_keyval(nint ev, out uint key);
}
