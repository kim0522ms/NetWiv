using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class DevToolsChecks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        var inspectors = new List<Inspector>();
        Task work = Task.CompletedTask;
        try { app.Run(session => new ValueTask(work = Exercise(session))); }
        finally
        {
            try
            {
                work.GetAwaiter().GetResult();
                foreach (var inspector in inspectors) inspector.AssertWindowsClosed();
            }
            finally { foreach (var inspector in inspectors) inspector.Dispose(); }
        }
        if (!backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0)
            throw new InvalidOperationException("Inspector shutdown retained native callback owners.");
        Console.WriteLine("PASS: actual WebKit inspector open/close and native-window close, disabled configuration and shutdown cleanup");

        async Task Exercise(DesktopSession session)
        {
            try
            {
                string? requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
                string display = await session.Dispatcher.InvokeAsync(SmokeNative.DisplayType);
                if (requested == "x11" && display != "GdkX11Display" || requested == "wayland" && display != "GdkWaylandDisplay")
                    throw new InvalidOperationException("Inspector did not use the requested native display backend.");
                var main = await session.CreateWindowAsync(new WindowOptions { Id = "devtools", Width = 640, Height = 480 }, Options("main", true));
                var child = await main.CreateWebViewAsync("devtools-child", Options("child", true), new(0, 0, 260, 180));
                var disabled = await main.CreateWebViewAsync("devtools-disabled", Options("disabled", false), new(300, 0, 260, 180));
                foreach (var view in new[] { main.WebView, child, disabled }) await Ready(view);
                Inspector primary = await Observe(main.WebView, "main"), secondary = await Observe(child, "child"), denied = await Observe(disabled, "disabled");
                await State(main.WebView, primary, false); await State(child, secondary, false); await State(disabled, denied, false);
                await main.WebView.SetDevToolsAsync(true);
                await State(main.WebView, primary, true);
                await State(child, secondary, false);
                await main.WebView.SetDevToolsAsync(false);
                await State(main.WebView, primary, false);
                await main.WebView.SetDevToolsAsync(false); // Closing an already closed inspector is harmless.
                await child.SetDevToolsAsync(true);
                await State(child, secondary, true);
                await State(main.WebView, primary, false);
                await session.Dispatcher.InvokeAsync(() => { secondary.CloseNativeWindow(); return true; });
                await State(child, secondary, false);
                if (await session.Dispatcher.InvokeAsync(() => denied.DeveloperExtras))
                    throw new InvalidOperationException("The disabled view was created with native developer extras enabled.");
                bool rejected = false;
                try { await disabled.SetDevToolsAsync(true); }
                catch (NotSupportedException) { rejected = true; }
                if (!rejected) throw new InvalidOperationException("A configuration-disabled view admitted inspector opening.");
                if (((await disabled.GetCapabilitiesAsync()) & (WebViewCapabilities.DevTools | WebViewCapabilities.CloseDevTools)) != 0)
                    throw new InvalidOperationException("The disabled view advertised unavailable inspector controls.");
                try { await ((IWebViewFeaturesHost)disabled.Host).SetDevToolsAsync(true); throw new InvalidOperationException("The raw disabled host admitted inspector opening."); }
                catch (NotSupportedException) { }
                await State(disabled, denied, false);
                if (await session.Dispatcher.InvokeAsync(() => denied.DeveloperExtras))
                    throw new InvalidOperationException("Rejected inspector opening enabled developer extras.");
                using var canceled = new CancellationTokenSource(); canceled.Cancel();
                try { await child.SetDevToolsAsync(true, canceled.Token); throw new InvalidOperationException("Canceled inspector opening was admitted."); }
                catch (OperationCanceledException) { }
                await State(child, secondary, false);
                // Leave both native inspector windows open: application shutdown must
                // destroy them even though the fixture retains observer references.
                await main.WebView.SetDevToolsAsync(true); await State(main.WebView, primary, true);
                await child.SetDevToolsAsync(true); await State(child, secondary, true);
            }
            finally { await session.StopAsync(); }
        }

        async Task<Inspector> Observe(DesktopWebView view, string name) => await view.Dispatcher.InvokeAsync(() =>
        {
            var inspector = new Inspector(view, "/devtools-" + name + ".html"); inspectors.Add(inspector); return inspector;
        });
        async Task State(DesktopWebView view, Inspector inspector, bool expected)
        {
            var deadline = Stopwatch.StartNew();
            bool? reported = null;
            InspectorState observed = new(false, false, false, false);
            do
            {
                reported = (await view.GetSnapshotAsync()).DevToolsOpen;
                observed = await view.Dispatcher.InvokeAsync(inspector.Read);
                if (reported == expected && observed.HasView == expected && observed.Mapped == expected && (!expected || observed.CorrectSource)) return;
                await Task.Delay(20);
            } while (deadline.Elapsed < TimeSpan.FromSeconds(15));
            throw new TimeoutException("The inspector snapshot did not match its actual native view/window state"
                + $" (expected={expected}, reported={reported}, nativeView={observed.HasView}, mapped={observed.Mapped}, source={observed.CorrectSource}, attached={observed.Attached}).");
        }
    }

    private static WebViewOptions Options(string name, bool enabled) => new()
    {
        DevTools = enabled, LocalPath = "devtools-" + name + ".html",
        ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html",
            Encoding.UTF8.GetBytes("<!doctype html><title>Owned inspector fixture</title><body>Synthetic inspector target")))
    };
    private static async Task Ready(DesktopWebView view)
    {
        var native = view.Host is LinuxWindow primary ? primary : ((LinuxWindow.LinuxChildWebView)view.Host).State;
        var deadline = Stopwatch.StartNew();
        do
        {
            try
            {
                if (await await view.Dispatcher.InvokeAsync(() => native.EvaluateOnUi("document.readyState==='complete'&&location.protocol==='netwiv:'")) == "true") return;
            }
            catch (OperationCanceledException) when (!view.IsClosed) { }
            await Task.Delay(20);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(15));
        throw new TimeoutException("The owned inspected document did not finish loading.");
    }

    private sealed class Inspector : IDisposable
    {
        private readonly nint inspector, browser, parent;
        private readonly string path;
        private readonly HashSet<nint> windows = [];
        internal Inspector(DesktopWebView view, string path)
        {
            this.path = path; parent = ((INativeWindowHandle)view.Parent.Host).Handle;
            nint overlay = gtk_bin_get_child(parent), children = gtk_container_get_children(overlay);
            try
            {
                for (nint link = children; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size))
                {
                    nint candidate = Marshal.ReadIntPtr(link);
                    if (g_type_check_instance_is_a(candidate, webkit_web_view_get_type()) == 0) continue;
                    if (Uri.TryCreate(Native.Utf8(Native.webkit_web_view_get_uri(candidate)), UriKind.Absolute, out Uri? source) && source.AbsolutePath == path)
                    { browser = candidate; break; }
                }
            }
            finally { g_list_free(children); }
            if (browser == 0) throw new InvalidOperationException("The exact owned inspected view was not found.");
            inspector = Native.g_object_ref(FeatureNative.webkit_web_view_get_inspector(browser));
        }
        internal bool DeveloperExtras => webkit_settings_get_enable_developer_extras(Native.webkit_web_view_get_settings(browser)) != 0;
        internal InspectorState Read()
        {
            nint view = webkit_web_inspector_get_web_view(inspector);
            if (view == 0) return new(false, false, false, false);
            nint window = gtk_widget_get_toplevel(view);
            // The inspector's WebView can exist before WebKit has parented it
            // into its detached window. It is not an open UI until mapped there.
            if (window == parent || g_type_check_instance_is_a(window, gtk_window_get_type()) == 0)
                return new(true, gtk_widget_get_mapped(view) != 0, false, webkit_web_inspector_is_attached(inspector) != 0);
            if (windows.Add(window)) Native.g_object_ref(window);
            string uri = Native.Utf8(webkit_web_inspector_get_inspected_uri(inspector));
            // WebKit's inspector Main.js updateWindowTitle sends a display label
            // through inspectedURLChanged; despite its name this need not be a URI.
            bool correctSource = uri == "netwiv://app" + path || uri == "app \u2014 " + path[1..];
            return new(true, gtk_widget_get_mapped(view) != 0 && gtk_widget_get_mapped(window) != 0,
                correctSource, webkit_web_inspector_is_attached(inspector) != 0);
        }
        internal void CloseNativeWindow()
        {
            nint view = webkit_web_inspector_get_web_view(inspector);
            if (view == 0) throw new InvalidOperationException("The owned native inspector window is not open.");
            nint window = gtk_widget_get_toplevel(view);
            if (!windows.Contains(window) || window == parent) throw new InvalidOperationException("The inspector window is outside the exact observed target.");
            gtk_window_close(window);
        }
        internal void AssertWindowsClosed()
        {
            if (windows.Any(window => gtk_widget_get_mapped(window) != 0 || FeatureNative.gtk_widget_get_visible(window) != 0))
                throw new InvalidOperationException("Application shutdown left an owned inspector window visible.");
        }
        public void Dispose() { foreach (nint window in windows) Native.g_object_unref(window); windows.Clear(); Native.g_object_unref(inspector); }
    }
    private sealed record InspectorState(bool HasView, bool Mapped, bool CorrectSource, bool Attached);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_widget_get_toplevel(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_mapped(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nuint gtk_window_get_type();
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_window_close(nint widget);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nuint webkit_web_view_get_type();
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nint webkit_web_inspector_get_web_view(nint inspector);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nint webkit_web_inspector_get_inspected_uri(nint inspector);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial int webkit_web_inspector_is_attached(nint inspector);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial int webkit_settings_get_enable_developer_extras(nint settings);
}
