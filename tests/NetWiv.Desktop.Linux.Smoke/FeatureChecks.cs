using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class FeatureChecks
{
    internal static async Task RunAsync(DesktopSession session)
    {
        VerifyGrabBreak();
        await using var server = new SyntheticPageServer();
        async Task<DesktopWindow> Create(string id, BrowserContextOptions? context = null) => await session.CreateWindowAsync(
            new WindowOptions { Id = id, Title = "Synthetic features", Width = 360, Height = 240 }, new WebViewOptions { Source = server.Url, Context = context });
        async Task<string> Eval(DesktopWebView view, string script)
        {
            var native = view.Host is LinuxWindow window ? window : ((LinuxWindow.LinuxChildWebView)view.Host).State;
            return await await session.Dispatcher.InvokeAsync(() => native.EvaluateOnUi(script));
        }
        async Task Ready(DesktopWebView view)
        {
            for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit;)
            {
                try { if (await Eval(view, "location.pathname==='/synthetic'&&document.readyState==='complete'") == "true") return; }
                catch (OperationCanceledException) { }
                await Task.Delay(25);
            }
            throw new TimeoutException("The synthetic feature page did not finish loading.");
        }
        var a = await Create("feature-a"); var b = await Create("feature-b");
        await Ready(a.WebView); await Ready(b.WebView);
        await Eval(a.WebView, "document.cookie='isolated=first;path=/';localStorage.setItem('isolated','first');true");
        Require(await Eval(b.WebView, "document.cookie===''&&localStorage.getItem('isolated')===null") == "true", "default context cookie/storage isolation");
        var shared = new BrowserContextOptions { ProfileId = "synthetic-shared" };
        var c = await Create("feature-c", shared); var d = await Create("feature-d", shared);
        await Ready(c.WebView); await Ready(d.WebView);
        // WebKit propagates writes and native clears to other web processes asynchronously.
        // Observe the peer without repeating the mutation or reloading the document.
        async Task ExpectSharedData(DesktopWebView peer, bool present, string name)
        {
            var condition = present
                ? "document.cookie.includes('shared=yes')&&localStorage.getItem('shared')==='yes'"
                : "!document.cookie.includes('shared=yes')&&localStorage.getItem('shared')===null";
            for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit;)
            {
                if (await Eval(peer, condition) == "true") { Console.WriteLine("PASS: " + name); return; }
                await Task.Delay(25);
            }
            throw new TimeoutException(name);
        }
        await Eval(c.WebView, "document.cookie='shared=yes;path=/';localStorage.setItem('shared','yes');true");
        await ExpectSharedData(d.WebView, true, "explicit context shares cookies/storage");
        await d.WebView.ClearBrowsingDataAsync(BrowsingDataKinds.Cookies | BrowsingDataKinds.LocalStorage);
        await ExpectSharedData(c.WebView, false, "context-scoped native browsing-data deletion");
        Require(await Eval(a.WebView, "document.cookie.includes('isolated=first')&&localStorage.getItem('isolated')==='first'") == "true", "clearing shared data preserves isolated data");

        var child = await a.CreateWebViewAsync("synthetic-child", new WebViewOptions { Source = server.Url }, new LogicalRect(10, 20, 160, 100));
        await Ready(child);
        await InputChecks.RunAsync(session, a, child, script => Eval(child, script));
        await Eval(child, "globalThis.syntheticPreserved=73;true");
        await child.SetVisibleAsync(false); await a.SetVisibleAsync(false); await a.ShowAsync();
        Require(await session.Dispatcher.InvokeAsync(() =>
        {
            var overlay = gtk_bin_get_child(((INativeWindowHandle)a.Host).Handle);
            var children = gtk_container_get_children(overlay);
            try { var last = children; while (Marshal.ReadIntPtr(last, IntPtr.Size) != 0) last = Marshal.ReadIntPtr(last, IntPtr.Size); return gtk_widget_get_visible(Marshal.ReadIntPtr(last)) == 0; }
            finally { g_list_free(children); }
        }), "parent show preserves hidden child");
        await child.ReparentAsync(b, new LogicalRect(5, 8, 180, 110));
        Require(child.Parent == b && await Eval(child, "globalThis.syntheticPreserved") == "73", "native child reparent preserves document and ownership");
        await a.CloseAsync(); Require(!child.IsClosed, "old parent close preserves reparented child");

        await b.SetSizeAsync(new LogicalSize(410, 270));
        await b.SetResizableAsync(false); await b.SetDecorationsAsync(false);
        var snapshot = await b.GetSnapshotAsync();
        Require(!snapshot.Resizable && !snapshot.Decorated && snapshot.ScaleFactor > 0, "native window snapshot and mutations");
        var monitors = await session.GetMonitorsAsync(); Require(monitors.Count > 0 && monitors.All(m => m.ScaleFactor > 0), "native monitor scale metadata");
        Require(await session.GetCurrentMonitorAsync(b) is not null && await session.GetMonitorFromPointAsync(monitors[0].Position) is not null
            && await session.GetMonitorFromPointAsync(new PhysicalPoint(int.MinValue, int.MinValue)) is null, "native current/point monitor lookup");
        var epoch = await Eval(c.WebView, "globalThis.__NETWIV_DESKTOP__.epoch");
        using var revoked = CancellationTokenSource.CreateLinkedTokenSource(c.DocumentLifetime);
        var context = new EndpointContext(c.Id, server.Url, epoch) { DocumentLifetime = revoked.Token };
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (c.Subscribe(change => { if (change.Kind == WindowEventKind.ScaleChanged) changed.TrySetResult(); }))
        {
            await session.InvokeForDocumentAsync(context, window =>
            {
                // GTK emits notify synchronously inside a document-authorized native operation.
                g_object_notify(((INativeWindowHandle)window.Host).Handle, "scale-factor");
                revoked.Cancel();
                return ValueTask.CompletedTask;
            });
            await changed.Task.Observed();
            Require(!session.IsDocumentCurrent(context), "native notification remains runnable after originating lease revocation");
            await Ready(c.WebView);
        }
        if (Environment.GetEnvironmentVariable("GDK_BACKEND") == "x11")
        {
            await b.SetPositionAsync(new PhysicalPoint(120, 100));
            if (Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") == "1")
            {
                using var deadline = new CancellationTokenSource(Observation.Limit);
                while ((await b.GetSnapshotAsync()).Position != new PhysicalPoint(120, 100))
                    await Task.Delay(20, deadline.Token);
            }
            snapshot = await b.GetSnapshotAsync();
            var actual = await session.Dispatcher.InvokeAsync(() => { gtk_window_get_position(((INativeWindowHandle)b.Host).Handle, out var x, out var y); return DpiCoordinates.ToPhysical(new LogicalPoint(x, y), snapshot.ScaleFactor); });
            Require(snapshot.Position == actual, "native physical position readback at scale " + snapshot.ScaleFactor);
            if (Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") == "1") Require(snapshot.Position == new PhysicalPoint(120, 100), "physical move roundtrip on owned X11 display");
            if (Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") == "1")
            {
                await c.SetCursorGrabAsync(CursorGrabMode.Confined);
                try { await b.SetCursorGrabAsync(CursorGrabMode.Confined); throw new InvalidOperationException("A second pointer owner was accepted."); }
                catch (InvalidOperationException error) when (!error.Message.StartsWith("A second", StringComparison.Ordinal)) { }
                await b.SetCursorGrabAsync(CursorGrabMode.None); // A nonowner must not release C's grab.
                await c.SetCursorGrabAsync(CursorGrabMode.None); await b.SetCursorGrabAsync(CursorGrabMode.Confined);
                await b.SetVisibleAsync(false); await c.SetCursorGrabAsync(CursorGrabMode.Confined); await c.SetCursorGrabAsync(CursorGrabMode.None); await b.ShowAsync();
                Require(true, "pointer owner rejection, nonowner release and unmap cleanup");
                await GrabAfterRemap(b);
                await b.SetVisibleAsync(false); await b.ShowAsync(); await GrabAfterRemap(b);
                await session.Dispatcher.InvokeAsync(() => { EmitStaleUnmap(((INativeWindowHandle)b.Host).Handle); return true; });
                try { await c.SetCursorGrabAsync(CursorGrabMode.Confined); throw new InvalidOperationException("A stale unmap released the new pointer grab."); }
                catch (InvalidOperationException error) when (!error.Message.StartsWith("A stale", StringComparison.Ordinal)) { }
                await b.SetCursorGrabAsync(CursorGrabMode.None); await c.SetCursorGrabAsync(CursorGrabMode.Confined); await c.SetCursorGrabAsync(CursorGrabMode.None);
                Require(true, "stale native unmap event preserves remapped window pointer ownership");
            }
        }
        await child.SetZoomAsync(1.25); Require(Math.Abs((await child.GetSnapshotAsync()).ZoomFactor - 1.25) < .001, "child native zoom");
        await child.SetUserAgentAsync("NetWivSynthetic/1");
        Require(await Eval(child, "navigator.userAgent") == "NetWivSynthetic/1", "native WebKit user agent");
        await child.SetBackgroundColorAsync(new RgbaColor(10, 20, 30, 255));
        var printing = child.ShowPrintDialogAsync().AsTask();
        nint dialog = 0;
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit && dialog == 0;) { dialog = await session.Dispatcher.InvokeAsync(FindPrintDialog); if (dialog == 0) await Task.Delay(25); }
        if (dialog == 0) throw new TimeoutException("GTK print dialog did not open.");
        await session.Dispatcher.InvokeAsync(() => { gtk_dialog_response(dialog, -6); return true; });
        await printing.Observed(); Require(true, "async native system print dialog cancellation");
        await b.CloseAsync(); Require(child.IsClosed, "current parent close destroys child");
        var blocked = await c.CreateWebViewAsync("synthetic-blocked-child", new WebViewOptions { Source = server.Url }, new LogicalRect(0, 0, 120, 80));
        await Ready(blocked);
        var blockedNative = ((LinuxWindow.LinuxChildWebView)blocked.Host).State;
        var busy = await session.Dispatcher.InvokeAsync(() => blockedNative.EvaluateOnUi("const hold=new XMLHttpRequest();hold.open('GET','/hold',false);hold.send();true"));
        await server.Held.Task.Observed();
        var moving = blocked.ReparentAsync(d, new LogicalRect(0, 0, 120, 80)).AsTask();
        using (var deadline = new CancellationTokenSource(Observation.Limit))
            while (!ReferenceEquals(blocked.Parent, d) && !moving.IsCompleted) await Task.Delay(10, deadline.Token);
        var closingBlocked = blocked.CloseAsync().AsTask();
        try { await moving; throw new InvalidOperationException("A blocked renderer refresh was reported as successful."); }
        catch (ObjectDisposedException) { }
        await closingBlocked.Observed();
        Require(moving.IsCompleted && blocked.IsClosed, "concurrent close ends a busy child refresh and releases ownership");
        server.Release.TrySetResult();
        try { await busy.Observed(); } catch (OperationCanceledException) { }
        await c.CloseAsync(); await d.CloseAsync();
        var directory = Path.Combine(Path.GetTempPath(), "netwiv-profile-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profile = new BrowserContextOptions { ProfileId = "synthetic", Ephemeral = false, Directory = directory };
            var p = await Create("persistent-first", profile); await Ready(p.WebView);
            await Eval(p.WebView, "document.cookie='persisted=yes;max-age=86400;path=/';localStorage.setItem('persisted','yes');true");
            // The page hands both writes to WebKit's network process. Closing the last view before it has them
            // loses them for good, so another view of the profile has to see the values first.
            const string persisted = "document.cookie.includes('persisted=yes')&&localStorage.getItem('persisted')==='yes'";
            var peer = await Create("persistent-peer", profile); await Ready(peer.WebView);
            for (var waited = System.Diagnostics.Stopwatch.StartNew(); await Eval(peer.WebView, persisted) != "true";)
            {
                if (waited.Elapsed >= Observation.Limit) throw new TimeoutException("The profile did not receive its cookie and storage values.");
                await Task.Delay(25);
            }
            await peer.CloseAsync();
            // Hold the engine at the end of its work. The next view must wait for the final values instead of missing them.
            var engines = LinuxProfile.Engines(Path.Combine(directory, "synthetic"));
            Require(engines.Count == 1, "one network process owns the persistent profile");
            foreach (var engine in engines) if (kill(engine, 19) != 0) throw new InvalidOperationException("The network process could not be paused.");
            var resumed = Task.Run(async () => { await Task.Delay(1500); foreach (var engine in engines) _ = kill(engine, 18); });
            await p.CloseAsync();
            var reopened = await Create("persistent-reopened", profile); await Ready(reopened.WebView);
            Require(await Eval(reopened.WebView, persisted) == "true", "persistent cookie/storage profile reopen");
            await resumed;
            await reopened.CloseAsync();
        }
        finally
        {
            // WebKit's storage process can still create the origin file after the last view closes.
            for (var waited = System.Diagnostics.Stopwatch.StartNew(); Directory.Exists(directory);)
            {
                try { Directory.Delete(directory, recursive: true); break; }
                catch (IOException) when (waited.Elapsed < Observation.Limit) { await Task.Delay(50); }
            }
        }
    }
    [System.Runtime.InteropServices.LibraryImport("libc")] private static partial int kill(int process, int signal);
    private static void Require(bool value, string name) { if (!value) throw new InvalidOperationException(name); Console.WriteLine("PASS: " + name); }
    private static async Task GrabAfterRemap(DesktopWindow window)
    {
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit;)
        {
            try { await window.SetCursorGrabAsync(CursorGrabMode.Confined); return; }
            catch (InvalidOperationException error) when (error.Message == "The pointer could not be confined.") { }
            await Task.Delay(10);
        }
        throw new TimeoutException("The remapped native window did not become viewable for pointer confinement.");
    }
    private static unsafe void VerifyGrabBreak()
    {
        var keyboard = new InteractionNative.GrabBroken { Keyboard = 1 };
        var pointer = new InteractionNative.GrabBroken { Keyboard = 0 };
        Require(!LinuxWindow.IsPointerGrabBreak((nint)(&keyboard)) && LinuxWindow.IsPointerGrabBreak((nint)(&pointer)), "keyboard grab break preserves pointer ownership");
    }
    private static unsafe void EmitStaleUnmap(nint widget)
    {
        if (InteractionNative.gtk_widget_get_mapped(widget) == 0) throw new InvalidOperationException("The pointer owner must be remapped before the stale event.");
        var ev = gdk_event_new(15); // GDK_UNMAP
        try
        {
            ((EventAny*)ev)->Window = Native.g_object_ref(FeatureNative.gtk_widget_get_window(widget));
            ((EventAny*)ev)->SendEvent = 1;
            g_signal_emit_by_name(widget, "unmap-event", ev, out _);
        }
        finally { gdk_event_free(ev); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct EventAny { internal int Type; internal nint Window; internal sbyte SendEvent; }
    private static nint FindPrintDialog()
    {
        var list = gtk_window_list_toplevels();
        try { for (var link = list; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size)) { var window = Marshal.ReadIntPtr(link); if (g_type_check_instance_is_a(window, gtk_print_unix_dialog_get_type()) != 0) return window; } return 0; }
        finally { g_list_free(list); }
    }
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_visible(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_list_toplevels();
    [LibraryImport("libgtk-3.so.0")] private static partial nuint gtk_print_unix_dialog_get_type();
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_dialog_response(nint dialog, int response);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_window_get_position(nint window, out int x, out int y);
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial void g_object_notify(nint instance, string property);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial void g_signal_emit_by_name(nint instance, string signal, nint ev, out int handled);
    [LibraryImport("libgdk-3.so.0")] private static partial nint gdk_event_new(int type);
    [LibraryImport("libgdk-3.so.0")] private static partial void gdk_event_free(nint ev);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
}
