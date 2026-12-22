using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class CreationChecks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Task? work = null;
        app.Run(session => { work = CheckAsync(session); return new ValueTask(work); });
        (work ?? throw new InvalidOperationException("The creation fixture did not start.")).GetAwaiter().GetResult();
        if (!backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0)
            throw new InvalidOperationException("Window creation retained native owners after stop.");
        Console.WriteLine("PASS: native titled multiwindow creation, size/visibility readback, find/close and failed-native-creation rollback");
    }
    private static async Task CheckAsync(DesktopSession session)
    {
        try
        {
            var a = await session.CreateWindowAsync(new() { Id = "create-visible", Title = "Synthetic visible 한국어", Width = 311, Height = 229 }, Blank);
            var b = await session.CreateWindowAsync(new() { Id = "create-hidden", Title = "Synthetic hidden 🧪", Width = 317, Height = 193, Visible = false }, Blank);
            await Verify(a, "Synthetic visible 한국어", 311, 229, true);
            await Verify(b, "Synthetic hidden 🧪", 317, 193, false);
            Require(ReferenceEquals(session.GetWindow(a.Id), a) && session.TryGetWindow(b.Id, out var found) && ReferenceEquals(found, b)
                && session.Windows.Select(window => window.Id).ToHashSet().SetEquals(new[] { a.Id, b.Id }), "find/list exact live windows");
            Require(!session.TryGetWindow("missing-window", out _), "missing find does not select another window");
            try { session.GetWindow("missing-window"); throw new InvalidOperationException("Missing window lookup succeeded."); }
            catch (KeyNotFoundException) { }
            var before = await session.Dispatcher.InvokeAsync(Toplevels);
            await RootChecks.RejectWithoutLeakAsync(async () =>
            {
                try { await session.CreateWindowAsync(new() { Id = a.Id }, Blank); }
                catch (ArgumentException) { return; }
                throw new InvalidOperationException("Duplicate creation succeeded.");
            }, "A duplicate window ID");
            Require(before.SetEquals(await session.Dispatcher.InvokeAsync(Toplevels))
                && ReferenceEquals(session.GetWindow(a.Id), a), "duplicate ID leaves the original native owner unchanged");

            // Unsupported backdrop is rejected after GTK window/view/bootstrap allocation.
            // Compare only this isolated process's owned before/after identities; do not retain them.
            await RootChecks.RejectWithoutLeakAsync(async () =>
            {
                try { await session.CreateWindowAsync(new() { Id = "create-retry", Effect = WindowEffect.Blur }, Blank); }
                catch (NotSupportedException) { return; }
                throw new InvalidOperationException("Unsupported backdrop creation succeeded.");
            }, "An unsupported backdrop");
            Require(!session.TryGetWindow("create-retry", out _) && session.Windows.Count == 2
                && before.SetEquals(await session.Dispatcher.InvokeAsync(Toplevels)),
                "partial native creation rolls back registry, GTK toplevel and callback owners");
            try { session.GetWebView("create-retry:main"); throw new InvalidOperationException("Failed primary WebView remained registered."); }
            catch (KeyNotFoundException) { }
            var retried = await session.CreateWindowAsync(new() { Id = "create-retry", Title = "Retry after rollback", Width = 257, Height = 181, Visible = false }, Blank);
            await Verify(retried, "Retry after rollback", 257, 181, false);
            await b.ShowAsync(); await Verify(b, "Synthetic hidden 🧪", 317, 193, true);
            var handles = new[] { Handle(a), Handle(b), Handle(retried) };
            Require(handles.Distinct().Count() == 3, "multiple windows have independent native ownership");
            await b.CloseAsync();
            Require(b.IsClosed && !a.IsClosed && !retried.IsClosed && !session.TryGetWindow(b.Id, out _)
                && !(await session.Dispatcher.InvokeAsync(Toplevels)).Contains(handles[1]), "closing a selected window removes only that native owner");
            await a.CloseAsync(); await retried.CloseAsync();
            var remaining = await session.Dispatcher.InvokeAsync(Toplevels);
            Require(session.Windows.Count == 0 && handles.All(handle => !remaining.Contains(handle)),
                "all fixture-owned native windows release before app stop");
        }
        finally { await session.StopAsync(); }

        async Task Verify(DesktopWindow window, string title, int width, int height, bool visible)
        {
            for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit;)
            {
                var snapshot = await window.GetSnapshotAsync();
                var native = await session.Dispatcher.InvokeAsync(() =>
                {
                    var handle = Handle(window);
                    FeatureNative.gtk_window_get_size(handle, out var actualWidth, out var actualHeight);
                    return (Title: SmokeNative.Title(handle), Width: actualWidth, Height: actualHeight, Visible: FeatureNative.gtk_widget_get_visible(handle) != 0);
                });
                if (native == (title, width, height, visible) && snapshot.ClientSize == new LogicalSize(width, height) && snapshot.Visible == visible) return;
                await Task.Delay(10);
            }
            throw new TimeoutException("Native creation size/title/visibility did not match: " + window.Id);
        }
    }
    private static nint Handle(DesktopWindow window) => ((INativeWindowHandle)window.Host).Handle;
    internal static bool NativeWindowExists(nint handle) => Toplevels().Contains(handle);
    private static readonly WebViewOptions Blank = new() { Source = new Uri("about:blank") };
    private static HashSet<nint> Toplevels()
    {
        var list = gtk_window_list_toplevels();
        var result = new HashSet<nint>();
        try { for (var link = list; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size)) result.Add(Marshal.ReadIntPtr(link)); }
        finally { g_list_free(list); }
        return result;
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_list_toplevels();
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
}
