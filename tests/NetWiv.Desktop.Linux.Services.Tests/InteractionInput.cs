using System.Runtime.InteropServices;

internal static partial class InteractionInput
{
    // This test owns a fixed panel containing exactly one systray item. Locate
    // that panel by its retained process identity, then click the sole slot.
    // This is not an AppIndicator rectangle API or a search of a user desktop.
    internal static async Task<(int X, int Y)> PanelPoint(uint processId)
    {
        (int X, int Y)? slot = null;
        await LinuxInteractionChecks.Eventually(() => Task.FromResult((slot = FindSlot(processId)).HasValue), "mapped tray slot");
        return slot!.Value;
    }
    private static (int X, int Y)? FindSlot(uint processId)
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
                if (XTranslateCoordinates(display, root, window, x + 16, y + (int)height / 2, out _, out _, out var slot) == 0 || slot == 0) continue;
                return (x + 16, y + checked((int)height / 2));
            }
            return null;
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
    // The owned display has one menu at a time. Never take a grab away
    // from GTK while checking whether its popup has actually mapped.
    internal static async Task WaitForPopup(bool visible = true)
    {
        var display = Open();
        try
        {
            var popup = XInternAtom(display, "_NET_WM_WINDOW_TYPE_POPUP_MENU", 0);
            await LinuxInteractionChecks.Eventually(() =>
            {
                // Keep the tree and its attributes consistent across popup dismissal.
                // The server belongs exclusively to this test. Never wait while grabbed.
                XGrabServer(display);
                nint children = 0;
                try
                {
                    if (XQueryTree(display, XDefaultRootWindow(display), out _, out _, out children, out var count) == 0)
                        throw new InvalidOperationException("Cannot read the owned X11 window tree.");
                    for (int i = 0; i < count; i++)
                    {
                        var window = (nuint)Marshal.ReadIntPtr(children, i * IntPtr.Size);
                        if (Property(display, window, "_NET_WM_WINDOW_TYPE").Contains(popup) &&
                            XGetWindowAttributes(display, window, out var attributes) != 0 && attributes.MapState == 2)
                            return Task.FromResult(visible);
                    }
                    return Task.FromResult(!visible);
                }
                finally
                {
                    XUngrabServer(display);
                    XSync(display, 0);
                    if (children != 0) XFree(children);
                }
            }, visible ? "GTK popup mapping" : "GTK popup dismissal");
        }
        finally { XCloseDisplay(display); }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowAttributes
    {
        internal int X, Y, Width, Height, Border, Depth;
        internal nint Visual, Root;
        internal int Class, BitGravity, WinGravity, BackingStore;
        internal nuint BackingPlanes, BackingPixel;
        internal int SaveUnder;
        internal nuint Colormap;
        internal int Installed, MapState;
        internal nint AllEvents, Events, Propagation;
        internal int OverrideRedirect;
        internal nint Screen;
    }
    [LibraryImport("libX11.so.6")] private static partial int XGrabServer(nint display);
    [LibraryImport("libX11.so.6")] private static partial int XUngrabServer(nint display);
    [LibraryImport("libX11.so.6")] private static partial int XQueryTree(nint display, nuint window, out nuint root, out nuint parent, out nint children, out uint count);
    [LibraryImport("libX11.so.6")] private static partial int XGetWindowAttributes(nint display, nuint window, out WindowAttributes attributes);

    [LibraryImport("libgtk-3.so.0", EntryPoint = "gtk_window_set_focus")]
    internal static partial void SetWindowFocus(nint window, nint focus);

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
