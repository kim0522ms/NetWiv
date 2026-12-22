using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class FocusChecks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var application = builder.Build();
        Task? work = null;
        application.Run(session => { work = RunAndStopAsync(session, backend); return new ValueTask(work); });
        (work ?? throw new InvalidOperationException("The focus fixture did not start.")).GetAwaiter().GetResult();
        if (!backend.IsNativeStateReleased) throw new InvalidOperationException("The focus fixture retained native owners.");
    }

    private static async Task RunAndStopAsync(DesktopSession session, LinuxDesktopBackend backend)
    {
        try { await RunAsync(session, backend); }
        finally { await session.StopAsync(); }
    }

    internal static async Task RunAsync(DesktopSession session, LinuxDesktopBackend backend)
    {
        var sequence = 0;
        async Task<DesktopWindow> Create(WindowOptions? options = null) => await session.CreateWindowAsync(
            (options ?? new WindowOptions()) with { Id = "focus-" + ++sequence, Title = "Synthetic GTK focus", Width = 280, Height = 180 }, Page);
        var a = await Create();
        FocusObserver? observer = null;
        try
        {
            var x11 = await session.Dispatcher.InvokeAsync(() => Native.Utf8(FeatureNative.g_type_name_from_instance(FeatureNative.gdk_display_get_default())) == "GdkX11Display");
            Require(backend.SupportsWindowFocusPolicy == x11, "actual initialized display determines focus policy support");
            var capabilities = await a.GetCapabilitiesAsync();
            Require(((capabilities & WindowCapabilities.Focusable) != 0) == x11, "truthful focusability capability");
            Require((await a.GetSnapshotAsync()).Focusable == (x11 ? true : null), "native focusability snapshot");
            if (!x11)
            {
                await Unsupported(async () => { await Create(new WindowOptions { InitiallyFocused = false }); });
                await Unsupported(async () => { await Create(new WindowOptions { Focusable = false }); });
                await Unsupported(async () => { await a.SetFocusableAsync(false); });
                await Unsupported(async () => { await a.CreateWebViewAsync("unsupported", Page, new(0, 0, 100, 80), true); });
                await a.FocusAsync(); await a.WebView.FocusAsync();
                Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(a)) == Primary(a)), "Wayland default browser focus unchanged");
                Console.WriteLine("PASS: native Wayland default focus and explicit unsupported nondefault focus policy");
                return;
            }
            if (Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") != "1")
                throw new InvalidOperationException("The focus acceptance fixture requires an owned X11 window manager.");
            await WaitAsync(async () => (await a.GetSnapshotAsync()).Focused, "eligible initial activation");
            var primary = await session.Dispatcher.InvokeAsync(() => Primary(a));
            Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(a)) == primary), "eligible initial primary browser entry");
            await WaitAsync(async () => await EvalAsync(a, "document.title==='Synthetic focus'&&document.readyState==='complete'&&!!document.body") == "true", "entry page loaded");
            await EvalAsync(a, "document.body.innerHTML='<input id=first><input id=last>';true");
            await a.WebView.FocusAsync(WebViewFocusDirection.Previous);
            await WaitAsync(async () => await EvalAsync(a, "document.activeElement.id==='last'") == "true", "backward entry reaches last input");
            await a.WebView.FocusAsync(WebViewFocusDirection.Next);
            await WaitAsync(async () => await EvalAsync(a, "document.activeElement.id==='first'") == "true", "forward entry reaches first input");
            observer = await session.Dispatcher.InvokeAsync(() => new FocusObserver(Handle(a)));

            foreach (var options in new[]
            {
                new WindowOptions { InitiallyFocused = false },
                new WindowOptions { InitiallyFocused = false, State = WindowState.Maximized },
                new WindowOptions { InitiallyFocused = true, Visible = false },
                new WindowOptions { InitiallyFocused = true, State = WindowState.Minimized },
                new WindowOptions { InitiallyFocused = true, Enabled = false },
                new WindowOptions { InitiallyFocused = true, Focusable = false }
            })
            {
                observer.Reset();
                var b = await Create(options);
                try
                {
                    await PreservedAsync(a, observer);
                    var snapshot = await b.GetSnapshotAsync();
                    Require(snapshot.Focusable == options.Focusable && snapshot.Enabled == options.Enabled, "focusability independent of enabled");
                    Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(b)) == 0), "ineligible initial creation does not enter primary browser");
                    if (options.Visible == false)
                    {
                        await b.ShowAsync(); await PreservedAsync(a, observer);
                        Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(b)) == 0), "hidden initial request consumed without show replay");
                    }
                    if (!options.InitiallyFocused && options.State == WindowState.Normal)
                    {
                        await b.SetVisibleAsync(false); await b.ShowAsync(); await PreservedAsync(a, observer);
                        Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(b)) == 0), "unfocused creation does not replay entry on later show");
                    }
                    if (options.State == WindowState.Minimized)
                    {
                        await b.SetStateAsync(WindowState.Normal); await PreservedAsync(a, observer);
                        Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(b)) == 0), "minimized initial request consumed without restore replay");
                    }
                    if (!options.Focusable || !options.Enabled)
                    {
                        await Rejected(() => b.FocusAsync()); await Rejected(() => b.WebView.FocusAsync());
                        await b.SetEnabledAsync(!options.Enabled);
                        Require((await b.GetSnapshotAsync()).Focusable == options.Focusable, "enabled mutation preserves focusability");
                        await b.SetEnabledAsync(options.Enabled);
                    }
                    if (!options.Focusable)
                    {
                        for (var waited = System.Diagnostics.Stopwatch.StartNew(); ;)
                        {
                            if (await EvalAsync(b, "document.readyState==='complete'&&!!document.body") == "true") break;
                            if (waited.Elapsed >= Observation.Limit) throw new TimeoutException("The DOM focus fixture did not load.");
                            await Task.Delay(10);
                        }
                        Require((await b.GetSnapshotAsync()).Enabled, "DOM request uses an enabled nonfocusable window");
                        Require(await EvalAsync(b, "document.body.innerHTML='<input id=focus>';document.getElementById('focus').focus();String(document.activeElement.id==='focus')") == "true", "actual DOM element focus request executes");
                        await PreservedAsync(a, observer);
                        var logicalFocus = await EvalAsync(b, "String(document.hasFocus())");
                        Require(logicalFocus is "true" or "false", "actual WebKit DOM focus observed");
                        Console.WriteLine("GTK nonfocusable DOM request: document.hasFocus=" + logicalFocus + ", native foreground preserved");
                    }
                }
                finally { await b.CloseAsync(); }
                await a.FocusAsync(); await WaitAsync(async () => (await a.GetSnapshotAsync()).Focused, "foreground restored between cases");
            }

            await a.WebView.FocusAsync();
            await a.SetFocusableAsync(false);
            Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(a)) == primary), "focusability change does not clear existing native browser focus");
            await Rejected(() => a.WebView.FocusAsync());
            var sibling = await a.CreateWebViewAsync("blocked", Page, new(0, 0, 120, 90), true);
            var siblingWidget = await session.Dispatcher.InvokeAsync(() => LastView(a));
            await session.Dispatcher.InvokeAsync(() => { InputNative.gtk_widget_grab_focus(siblingWidget); return true; });
            Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(a)) == primary), "native grab-focus default blocked before logical focus changes");
            await sibling.CloseAsync(); await a.SetFocusableAsync(true);

            var normal = await a.CreateWebViewAsync("default", Page, new(0, 0, 120, 90));
            Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(a)) == primary), "default child preserves current browser focus");
            var chosen = await a.CreateWebViewAsync("chosen", Page, new(0, 0, 120, 90), true);
            var chosenWidget = await session.Dispatcher.InvokeAsync(() => LastView(a));
            Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(a)) == chosenWidget), "explicit initial child entry in active eligible parent");

            var inactive = await Create(new WindowOptions { InitiallyFocused = false });
            try
            {
                observer.Reset();
                var skipped = await inactive.CreateWebViewAsync("skipped", Page, new(0, 0, 120, 90), true);
                await PreservedAsync(a, observer);
                Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(inactive)) == 0), "initial child never activates inactive parent");
                await Rejected(() => skipped.FocusAsync());
                await chosen.ReparentAsync(inactive, new(0, 0, 120, 90));
                await PreservedAsync(a, observer);
                await Rejected(() => chosen.FocusAsync());
                Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(inactive)) == 0), "reparent does not replay browser entry");
                await inactive.FocusAsync(); await WaitAsync(async () => (await inactive.GetSnapshotAsync()).Focused, "explicit parent activation");
                await chosen.FocusAsync();
                Require(await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(Handle(inactive)) == chosenWidget), "programmatic child focus uses current parent");
                await a.SetFocusableAsync(false); // old parent policy cannot affect a moved browser.
                await chosen.FocusAsync(); await a.SetFocusableAsync(true);
            }
            finally { await inactive.CloseAsync(); }
            await normal.CloseAsync();
            Console.WriteLine("PASS: owned X11 one-time activation, focusability/enable independence, native acquisition guard and current-parent child focus");
        }
        finally
        {
            if (observer is not null) await session.Dispatcher.InvokeAsync(() => { observer.Dispose(); return true; });
            await a.CloseAsync();
        }
    }

    private static readonly WebViewOptions Page = new() { ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", "<!doctype html><title>Synthetic focus</title><body>owned focus fixture"u8.ToArray())) };
    private static async Task<string> EvalAsync(DesktopWindow window, string script) =>
        await await window.Dispatcher.InvokeAsync(() => ((LinuxWindow)window.Host).EvaluateOnUi(script));
    private static nint Handle(DesktopWindow window) => ((INativeWindowHandle)window.Host).Handle;
    private static nint Primary(DesktopWindow window) => gtk_bin_get_child(gtk_bin_get_child(Handle(window)));
    private static nint LastView(DesktopWindow window)
    {
        var list = gtk_container_get_children(gtk_bin_get_child(Handle(window)));
        try { var last = list; while (Marshal.ReadIntPtr(last, IntPtr.Size) != 0) last = Marshal.ReadIntPtr(last, IntPtr.Size); return Marshal.ReadIntPtr(last); }
        finally { g_list_free(list); }
    }
    private static async Task PreservedAsync(DesktopWindow foreground, FocusObserver observer)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            Require((await foreground.GetSnapshotAsync()).Focused && observer.Lost == 0, "creation/show/restore must not transiently steal foreground");
            await Task.Delay(20);
        }
    }
    private static async Task WaitAsync(Func<Task<bool>> condition, string label)
    {
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit;) { if (await condition()) return; await Task.Delay(10); }
        throw new TimeoutException("GTK focus condition: " + label);
    }
    private static async Task Unsupported(Func<Task> action)
    {
        try { await action(); } catch (NotSupportedException) { return; }
        throw new InvalidOperationException("An unsupported focus policy was accepted.");
    }
    private static async Task Rejected(Func<ValueTask> action)
    {
        try { await action(); } catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("An ineligible focus acquisition was accepted.");
    }
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private sealed class FocusObserver : IDisposable
    {
        private readonly nint window;
        private nint root;
        private ulong signal;
        private int lost;
        internal int Lost => Volatile.Read(ref lost);
        internal void Reset() => Volatile.Write(ref lost, 0);
        internal unsafe FocusObserver(nint window)
        {
            this.window = window;
            root = GCHandle.ToIntPtr(GCHandle.Alloc(this));
            signal = Native.g_signal_connect_data(window, "focus-out-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&LostFocus, root, 0, 0);
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int LostFocus(nint widget, nint ev, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            Interlocked.Increment(ref ((FocusObserver)GCHandle.FromIntPtr(data).Target!).lost);
            return 0;
        }
        public void Dispose()
        {
            Native.g_signal_handler_disconnect(window, signal); signal = 0;
            GCHandle.FromIntPtr(root).Free(); root = 0;
        }
    }
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_get_focus(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint window);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
}
