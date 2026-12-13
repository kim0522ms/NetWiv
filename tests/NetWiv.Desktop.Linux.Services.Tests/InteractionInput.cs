using System.Runtime.InteropServices;

internal static partial class InteractionInput
{
    // This test owns a fixed panel containing exactly one systray item. Locate
    // that panel by its retained process identity, then click the sole slot.
    // This is not an AppIndicator rectangle API or a search of a user desktop.
    internal static (int X, int Y) PanelPoint(uint processId)
    {
        var display = Open();
        try
        {
            var root = XDefaultRootWindow(display);
            foreach (var window in Property(display, root, "_NET_CLIENT_LIST"))
            {
                if (Property(display, window, "_NET_WM_PID").FirstOrDefault() != processId) continue;
                if (XGetGeometry(display, window, out _, out _, out _, out var width, out var height, out _, out _) == 0 || width < 128 || height > 128) continue;
                if (XTranslateCoordinates(display, window, root, 0, 0, out var x, out var y, out _) == 0) continue;
                return (x + 16, y + checked((int)height / 2));
            }
            throw new InvalidOperationException("The exact owned panel window was not mapped.");
        }
        finally { XCloseDisplay(display); }
    }
    private static nuint[] Property(nint display, nuint window, string name)
    {
        var atom = XInternAtom(display, name, 1);
        if (atom == 0) return [];
        if (XGetWindowProperty(display, window, atom, 0, 1024, 0, 0, out _, out var format, out var count, out _, out var data) != 0)
            throw new InvalidOperationException("The owned X11 property query failed.");
        try
        {
            if (format != 32 || count > 1024) return [];
            var values = new nuint[(int)count];
            for (var i = 0; i < values.Length; i++) values[i] = (nuint)Marshal.ReadIntPtr(data, i * IntPtr.Size);
            return values;
        }
        finally { if (data != 0) XFree(data); }
    }
    internal static void Keys(params nuint[] symbols)
    {
        var display = Open();
        try
        {
            foreach (var symbol in symbols) if (XTestFakeKeyEvent(display, XKeysymToKeycode(display, symbol), 1, 0) == 0) throw new InvalidOperationException("XTest key press failed.");
            foreach (var symbol in symbols.Reverse()) if (XTestFakeKeyEvent(display, XKeysymToKeycode(display, symbol), 0, 0) == 0) throw new InvalidOperationException("XTest key release failed.");
            XSync(display, 0);
        }
        finally { XCloseDisplay(display); }
    }
    internal static void Move(int x, int y)
    {
        var display = Open();
        try
        {
            if (XTestFakeMotionEvent(display, -1, x, y, 0) == 0) throw new InvalidOperationException("XTest motion failed.");
            XSync(display, 0);
        }
        finally { XCloseDisplay(display); }
    }

    internal static void Click(int x, int y, uint button = 3)
    {
        var display = Open();
        try
        {
            if (XTestFakeMotionEvent(display, -1, x, y, 0) == 0 || XTestFakeButtonEvent(display, button, 1, 0) == 0 || XTestFakeButtonEvent(display, button, 0, 0) == 0)
                throw new InvalidOperationException("XTest owned-panel click failed.");
            XSync(display, 0);
        }
        finally { XCloseDisplay(display); }
    }
    private static nint Open()
    {
        if (Environment.GetEnvironmentVariable("NETWIV_TEST_INTERACTION_SESSION") is null) throw new InvalidOperationException("XTest requires the owned interaction helper.");
        var display = XOpenDisplay(0);
        return display != 0 ? display : throw new InvalidOperationException("The private X11 test display is unavailable.");
    }
    [LibraryImport("libX11.so.6")] private static partial nint XOpenDisplay(nint name);
    [LibraryImport("libX11.so.6")] private static partial nuint XDefaultRootWindow(nint display);
    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)] private static partial nuint XInternAtom(nint display, string name, int onlyIfExists);
    [LibraryImport("libX11.so.6")] private static partial int XGetWindowProperty(nint display, nuint window, nuint property, nint offset, nint length, int delete, nuint requestedType, out nuint actualType, out int format, out nuint count, out nuint after, out nint data);
    [LibraryImport("libX11.so.6")] private static partial int XGetGeometry(nint display, nuint window, out nuint root, out int x, out int y, out uint width, out uint height, out uint border, out uint depth);
    [LibraryImport("libX11.so.6")] private static partial int XTranslateCoordinates(nint display, nuint window, nuint target, int x, int y, out int translatedX, out int translatedY, out nuint child);
    [LibraryImport("libX11.so.6")] private static partial int XFree(nint data);
    [LibraryImport("libX11.so.6")] private static partial int XCloseDisplay(nint display);
    [LibraryImport("libX11.so.6")] private static partial byte XKeysymToKeycode(nint display, nuint symbol);
    [LibraryImport("libX11.so.6")] private static partial int XSync(nint display, int discard);
    [LibraryImport("libXtst.so.6")] private static partial int XTestFakeKeyEvent(nint display, uint key, int press, nuint delay);
    [LibraryImport("libXtst.so.6")] private static partial int XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);
    [LibraryImport("libXtst.so.6")] private static partial int XTestFakeButtonEvent(nint display, uint button, int press, nuint delay);
}
