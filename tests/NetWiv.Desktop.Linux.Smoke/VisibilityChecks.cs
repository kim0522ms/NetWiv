using System.Diagnostics;
using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class VisibilityChecks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Task? work = null;
        try { app.Run(session => new ValueTask(work = Exercise(session))); }
        finally { work?.GetAwaiter().GetResult(); }
        if (work is null) throw new InvalidOperationException("Application visibility checks did not start.");
        Require(backend.IsNativeStateReleased && LinuxWindow.CallbackRootCount == 0,
            "application visibility shutdown releases native owners and callback roots");
        Console.WriteLine("PASS: native application hide/show restores only owned visible windows, preserves children, handles hidden close/cancellation and stays resident");
    }

    private static async Task Exercise(DesktopSession session)
    {
        try
        {
            string? requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
            string display = await session.Dispatcher.InvokeAsync(SmokeNative.DisplayType);
            Require(requested is "x11" or "wayland" && display == (requested == "x11" ? "GdkX11Display" : "GdkWaylandDisplay"),
                "the fixture uses its requested native display backend");
            Require((await session.GetCapabilitiesAsync()).HasFlag(DesktopCapabilities.ApplicationVisibility), "application visibility capability");
            var a = await session.CreateWindowAsync(new() { Id = "app-visible-a", Width = 320, Height = 240 }, Blank);
            var b = await session.CreateWindowAsync(new() { Id = "app-visible-b", Width = 280, Height = 220 }, Blank);
            var hidden = await session.CreateWindowAsync(new() { Id = "app-prehidden", Visible = false }, Blank);
            var child = await a.CreateWebViewAsync("app-child-visible", new() { Source = new Uri("about:blank#app-visible") }, new(5, 5, 100, 70));
            var hiddenChild = await a.CreateWebViewAsync("app-child-hidden", new() { Source = new Uri("about:blank#app-hidden") }, new(120, 5, 100, 70));
            nint childWidget = await FindChild(a, "about:blank#app-visible");
            nint hiddenChildWidget = await FindChild(a, "about:blank#app-hidden");
            await hiddenChild.SetVisibleAsync(false);
            await Window(a, true); await Window(b, true); await Window(hidden, false);
            await Widget(childWidget, true, true); await Widget(hiddenChildWidget, false, false);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Cancelled(() => session.HideAsync(cancelled.Token));
            await Window(a, true); await Window(b, true); await Window(hidden, false);

            await session.HideAsync(); await session.HideAsync();
            await Window(a, false); await Window(b, false); await Window(hidden, false);
            await Widget(childWidget, true, false); await Widget(hiddenChildWidget, false, false);
            Require(session.State == DesktopSessionState.Running && session.Windows.Count == 3 && !child.IsClosed && !hiddenChild.IsClosed,
                "application hide preserves the live session and exact window/view owners");
            await Cancelled(() => session.ShowAsync(cancelled.Token));
            await Window(a, false); await Window(b, false);

            nint closedHandle = Handle(b);
            await b.CloseAsync();
            Require(b.IsClosed && !session.TryGetWindow(b.Id, out _) && !await session.Dispatcher.InvokeAsync(() => CreationChecks.NativeWindowExists(closedHandle)),
                "closing an application-hidden window releases its native owner");
            await session.ShowAsync(); await session.ShowAsync();
            await Window(a, true); await Window(hidden, false);
            await Widget(childWidget, true, true); await Widget(hiddenChildWidget, false, false);
            Require(session.Windows.Count == 2 && !await session.Dispatcher.InvokeAsync(() => CreationChecks.NativeWindowExists(closedHandle)),
                "application show never resurrects a closed owner");

            await a.SetVisibleAsync(false); await session.ShowAsync();
            await Window(a, false);
            await a.ShowAsync();
            await session.HideAsync(); await session.HideAsync(); await session.ShowAsync(); await session.ShowAsync();
            await Window(a, true); await Window(hidden, false);
            await Widget(childWidget, true, true); await Widget(hiddenChildWidget, false, false);
            nint aHandle = Handle(a), hiddenHandle = Handle(hidden);
            await a.CloseAsync(); await hidden.CloseAsync();
            Require(child.IsClosed && hiddenChild.IsClosed && session.Windows.Count == 0
                && !await session.Dispatcher.InvokeAsync(() => CreationChecks.NativeWindowExists(aHandle) || CreationChecks.NativeWindowExists(hiddenHandle)),
                "closing owners removes their children and native windows");
            await session.HideAsync(); await session.ShowAsync(); await session.HideAsync(); await session.ShowAsync();
            Require(session.State == DesktopSessionState.Running && session.Windows.Count == 0, "zero-window application visibility stays resident");
        }
        finally { await session.StopAsync(); }

        async Task Window(DesktopWindow window, bool visible)
        {
            await Widget(Handle(window), visible, visible);
            Require((await window.GetSnapshotAsync()).Visible == visible, "public application visibility snapshot matches GTK: " + window.Id);
        }
        async Task Widget(nint widget, bool visible, bool mapped)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                if (await session.Dispatcher.InvokeAsync(() => (FeatureNative.gtk_widget_get_visible(widget) != 0, gtk_widget_get_mapped(widget) != 0)) == (visible, mapped)) return;
                await Task.Delay(20);
            } while (elapsed.Elapsed < TimeSpan.FromSeconds(5));
            throw new TimeoutException("Application visibility did not reach the expected native visible/mapped state.");
        }
        async Task<nint> FindChild(DesktopWindow parent, string source)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                nint widget = await session.Dispatcher.InvokeAsync(() =>
                {
                    nint children = gtk_container_get_children(gtk_bin_get_child(Handle(parent)));
                    try
                    {
                        for (nint link = children; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size))
                        {
                            nint current = Marshal.ReadIntPtr(link);
                            if (g_type_check_instance_is_a(current, webkit_web_view_get_type()) != 0 && Native.Utf8(Native.webkit_web_view_get_uri(current)) == source) return current;
                        }
                        return (nint)0;
                    }
                    finally { g_list_free(children); }
                });
                if (widget != 0) return widget;
                await Task.Delay(20);
            } while (elapsed.Elapsed < TimeSpan.FromSeconds(5));
            throw new TimeoutException("The exact fixture-owned child widget did not load.");
        }
    }

    private static async Task Cancelled(Func<ValueTask> operation)
    {
        try { await operation(); throw new InvalidOperationException("A cancelled application visibility operation executed."); }
        catch (OperationCanceledException) { }
    }
    private static nint Handle(DesktopWindow window) => ((INativeWindowHandle)window.Host).Handle;
    private static readonly WebViewOptions Blank = new() { Source = new Uri("about:blank") };
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_mapped(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nuint webkit_web_view_get_type();
}
