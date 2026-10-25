using System.Runtime.InteropServices;

internal static partial class BenchmarkEngine
{
    internal static string Version
    {
        get
        {
            var display = Display();
            if (display == 0) throw new InvalidOperationException("GTK has no active display.");
            var type = Marshal.PtrToStringUTF8(TypeName(display));
            var requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
            if ((requested == "x11" && type != "GdkX11Display") || (requested == "wayland" && type != "GdkWaylandDisplay"))
                throw new InvalidOperationException("GTK did not select the requested native display backend.");
            Console.WriteLine("BENCH_DISPLAY " + type);
            return $"WebKitGTK {Major()}.{Minor()}.{Micro()}";
        }
    }
    [LibraryImport("libwebkit2gtk-4.1.so.0", EntryPoint = "webkit_get_major_version")] private static partial uint Major();
    [LibraryImport("libwebkit2gtk-4.1.so.0", EntryPoint = "webkit_get_minor_version")] private static partial uint Minor();
    [LibraryImport("libwebkit2gtk-4.1.so.0", EntryPoint = "webkit_get_micro_version")] private static partial uint Micro();
    [LibraryImport("libgdk-3.so.0", EntryPoint = "gdk_display_get_default")] private static partial nint Display();
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_type_name_from_instance")] private static partial nint TypeName(nint instance);
}
