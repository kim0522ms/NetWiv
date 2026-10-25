#if NETWIV_LINUX
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.BlazorApp;

internal static class LinuxBlazorSmoke
{
    internal static void VerifyDisplay()
    {
        var display = gdk_display_get_default();
        var actual = (display == 0 ? null : Marshal.PtrToStringUTF8(g_type_name_from_instance(display))) switch
        {
            "GdkX11Display" => "x11",
            "GdkWaylandDisplay" => "wayland",
            _ => throw new InvalidOperationException("The Blazor WebView requires a native X11 or Wayland display.")
        };
        var requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
        if ((requested is "x11" or "wayland") && requested != actual)
            throw new InvalidOperationException("The Blazor WebView did not use the requested native GTK display.");
        Console.WriteLine("PASS: Blazor native GTK " + actual + " display");
    }

    [DllImport("libgdk-3.so.0")] private static extern nint gdk_display_get_default();
    [DllImport("libgobject-2.0.so.0")] private static extern nint g_type_name_from_instance(nint instance);
}
#endif
