using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.Linux;

internal static partial class ChildChecks
{
    private static readonly IReadOnlyDictionary<string, (string Window, string View)> Identities =
        new Dictionary<string, (string, string)>
        {
            ["main"] = ("child-main", "child-main:main"), ["target"] = ("child-main", "child-target"),
            ["sibling"] = ("child-main", "child-sibling"), ["foreign"] = ("child-foreign", "child-foreign-target")
        };

    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        var bindings = new DesktopGuestBindings(); // No cross-window grants.
        bindings.Register(builder.Endpoints); builder.Lifecycles.Add(bindings);
        var reports = Channel.CreateBounded<Report>(64);
        builder.Endpoints.Add("child-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
        {
            string[] parts = value.Split('|');
            if (parts.Length != 7 || !Identities.TryGetValue(parts[1], out var expected)
                || context.WindowId != expected.Window || context.WebViewId != expected.View
                || context.Origin.Scheme != "netwiv" || context.Origin.Host != "app" || context.Origin.AbsolutePath != "/" + parts[1] + ".html"
                || context.DocumentEpoch != parts[3] || parts[2].Length != 64 || parts[2].Any(character => !char.IsAsciiHexDigit(character))
                || !int.TryParse(parts[4], out int width) || !int.TryParse(parts[5], out int height))
                throw new InvalidOperationException("Child SDK ingress lost its exact native owner/document identity.");
            if (!reports.Writer.TryWrite(new(parts[0], parts[1], parts[2], parts[3], width, height, parts[6])))
                throw new InvalidOperationException("Child SDK reports exceeded the fixture bound.");
            return ValueTask.FromResult(value);
        });
        foreach (string endpoint in new[] { "child-report", "desktop.app.info", "desktop.webview.list", "desktop.webview.info",
            "desktop.webview.bounds", "desktop.webview.visible", "desktop.webview.reparent", "desktop.webview.close" })
            builder.Permissions.AllowLocal(endpoint);
        using var app = builder.Build();
        Task work = Task.CompletedTask;
        try { app.Run(session => new ValueTask(work = Exercise(session))); }
        finally { work.GetAwaiter().GetResult(); }
        if (!backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0)
            throw new InvalidOperationException("Child SDK controls retained native owners after shutdown.");
        Console.WriteLine("PASS: actual child SDK identity, allocated bounds/viewport, independent visibility, foreign-target denial and selected close");

        async Task Exercise(DesktopSession session)
        {
            try
            {
                string? requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
                string display = await session.Dispatcher.InvokeAsync(SmokeNative.DisplayType);
                if (requested == "x11" && display != "GdkX11Display" || requested == "wayland" && display != "GdkWaylandDisplay")
                    throw new InvalidOperationException("Child checks did not use the requested native display backend.");
                var main = await session.CreateWindowAsync(new WindowOptions { Id = "child-main", Width = 640, Height = 480 }, Options("main"));
                var target = await main.CreateWebViewAsync("child-target", Options("target"), new(10, 20, 180, 100));
                var sibling = await main.CreateWebViewAsync("child-sibling", Options("sibling"), new(320, 200, 200, 130));
                var foreign = await session.CreateWindowAsync(new WindowOptions { Id = "child-foreign", Width = 400, Height = 300 },
                    new WebViewOptions { Source = new Uri("about:blank") });
                var foreignChild = await foreign.CreateWebViewAsync("child-foreign-target", Options("foreign"), new(15, 25, 210, 150));
                await Bounds(target, "target", new(10, 20, 180, 100));
                await Bounds(sibling, "sibling", new(320, 200, 200, 130));
                await Bounds(foreignChild, "foreign", new(15, 25, 210, 150));
                var unchanged = new[] { (main.WebView, "main"), (sibling, "sibling"), (foreignChild, "foreign") };
                var saved = new Dictionary<string, (NativeState Native, Report Document)>();
                foreach (var (view, name) in unchanged)
                    saved[name] = (await State(view, name), await Probe(view, name));
                Report original = await Probe(target, "target");
                await Invoke(target, "target", "resize");
                await Bounds(target, "target", new(35, 45, 240, 140));
                await Invoke(target, "target", "hide");
                if ((await State(target, "target")).Visible) throw new InvalidOperationException("The child SDK hide did not reach GTK.");
                await main.SetVisibleAsync(false); await main.ShowAsync();
                if ((await State(target, "target")).Visible) throw new InvalidOperationException("Showing the parent revealed a hidden child.");
                await Invoke(target, "target", "show");
                await Bounds(target, "target", new(35, 45, 240, 140));
                await Invoke(target, "target", "deny");
                Report after = await Probe(target, "target");
                if (original.Nonce != after.Nonce || original.Epoch != after.Epoch || target.Parent != main)
                    throw new InvalidOperationException("Child controls replaced its document or changed its native owner.");
                foreach (var (view, name) in unchanged)
                {
                    Report document = await Probe(view, name);
                    var before = saved[name];
                    if (await State(view, name) != before.Native || document.Nonce != before.Document.Nonce || document.Epoch != before.Document.Epoch)
                        throw new InvalidOperationException("A child control changed an unrelated view.");
                }
                await Invoke(main.WebView, "main", "close-target");
                if (!target.IsClosed || sibling.IsClosed || foreignChild.IsClosed || main.WebViews.Any(view => view.Id == target.Id))
                    throw new InvalidOperationException("Selected child closure changed another owner or retained the closed view.");
                await Probe(sibling, "sibling"); await Probe(foreignChild, "foreign"); await Probe(main.WebView, "main");
                await main.CloseAsync(); await foreign.CloseAsync();
                if (session.Windows.Count != 0) throw new InvalidOperationException("Child checks retained a native window.");
            }
            finally { await session.StopAsync(); }
        }

        async Task<Report> Invoke(DesktopWebView view, string name, string action)
        {
            string tag = Guid.NewGuid().ToString("N");
            await view.EvaluateAsync("void window.childFixture('" + action + "','" + tag + "');");
            return await Read(tag, name);
        }
        async Task<Report> Read(string tag, string name)
        {
            while (true)
            {
                Report report = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                if (report.Tag != tag || report.Name != name) continue;
                if (report.Status != "ok") throw new InvalidOperationException("Child SDK assertion failed: " + report.Status);
                return report;
            }
        }
        async Task<Report> Probe(DesktopWebView view, string name)
        {
            string tag = Guid.NewGuid().ToString("N");
            var deadline = Stopwatch.StartNew();
            do
            {
                try { await view.EvaluateAsync("void window.childFixture?.('probe','" + tag + "');"); }
                catch (OperationCanceledException) when (!view.IsClosed) { }
                catch (InvalidOperationException error) when (!view.IsClosed && error.Message == "The WebView has no initialized document.") { }
                await Task.Delay(30);
                while (reports.Reader.TryRead(out Report? report))
                    if (report.Tag == tag && report.Name == name)
                    {
                        if (report.Status != "ok") throw new InvalidOperationException("Child SDK readiness failed: " + report.Status);
                        return report;
                    }
            } while (deadline.Elapsed < TimeSpan.FromSeconds(15));
            throw new TimeoutException("The exact child document SDK did not become ready.");
        }
        async Task<NativeState> State(DesktopWebView view, string name) => await view.Dispatcher.InvokeAsync(() => ReadNative(view, name));
        async Task Bounds(DesktopWebView view, string name, LogicalRect expected)
        {
            var deadline = Stopwatch.StartNew();
            do
            {
                Report document = await Probe(view, name);
                NativeState native = await State(view, name);
                if (native.Visible && native.Bounds == expected && document.Width == expected.Width && document.Height == expected.Height) return;
                await Task.Delay(20);
            } while (deadline.Elapsed < TimeSpan.FromSeconds(15));
            throw new TimeoutException("The allocated child bounds and actual DOM viewport did not match.");
        }
    }

    private static WebViewOptions Options(string name) => new()
    {
        LocalPath = name + ".html",
        ResourceHandler = (request, _) =>
        {
            if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", Fixtures.Sdk));
            if (Fixtures.Modules.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
            string script = "<!doctype html><script type=module>import {connectDesktopClient,defineEndpoint,createDesktopApi} from '/netwiv-desktop.js';"
                + "const client=await connectDesktopClient(),api=createDesktopApi(client),name='" + name + "';"
                + "window.childFixture=async(action,tag)=>{let status='ok';try{const own=api.webview();"
                + "if((await api.app.info()).windowId!=='" + Identities[name].Window + "')throw Error('app identity');"
                + "const selected=(await api.webviews()).find(view=>view.webViewId==='" + Identities[name].View + "');"
                + "if(!selected||selected.windowId!=='" + Identities[name].Window + "'||selected.isPrimary!==" + (name == "main" ? "true" : "false") + ")throw Error('view identity');"
                + "if(action==='resize')await own.setBounds({x:35,y:45,width:240,height:140});"
                + "else if(action==='hide')await own.setVisible(false);else if(action==='show')await own.setVisible(true);"
                + "else if(action==='deny'){const target=api.webview({webViewId:'child-foreign-target'});"
                + "for(const call of [()=>target.setBounds({x:1,y:2,width:100,height:90}),()=>target.setVisible(false),()=>own.reparent('child-foreign',{x:1,y:2,width:100,height:90})]){"
                + "let denied=false;try{await call();}catch(error){if(error?.code!=='endpoint_failed')throw error;denied=true;}if(!denied)throw Error('foreign target admitted');}}"
                + "else if(action==='close-target')await api.webview({webViewId:'child-target'}).close();"
                + "else if(action!=='probe')throw Error('unknown fixture action');}catch(error){status='FAIL:'+String(error?.code??error?.message??'unexpected');}"
                + "await client.invoke(defineEndpoint('child-report'),tag+'|'+name+'|'+window.__NETWIV_DOCUMENT_NONCE__+'|'+window.__NETWIV_DESKTOP__.epoch+'|'+innerWidth+'|'+innerHeight+'|'+status);};</script>";
            return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(script)));
        }
    };

    private static NativeState ReadNative(DesktopWebView view, string name)
    {
        nint overlay = gtk_bin_get_child(((INativeWindowHandle)view.Parent.Host).Handle);
        nint children = gtk_container_get_children(overlay);
        try
        {
            for (nint link = children; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size))
            {
                nint widget = Marshal.ReadIntPtr(link);
                if (g_type_check_instance_is_a(widget, webkit_web_view_get_type()) == 0) continue;
                if (!Uri.TryCreate(Native.Utf8(Native.webkit_web_view_get_uri(widget)), UriKind.Absolute, out Uri? uri) || uri.AbsolutePath != "/" + name + ".html") continue;
                if (gtk_widget_translate_coordinates(widget, overlay, 0, 0, out int x, out int y) == 0)
                    throw new InvalidOperationException("The owned view has no allocated parent coordinates.");
                return new(new(x, y, gtk_widget_get_allocated_width(widget), gtk_widget_get_allocated_height(widget)), FeatureNative.gtk_widget_get_visible(widget) != 0);
            }
        }
        finally { g_list_free(children); }
        throw new InvalidOperationException("The exact owned child widget was not found.");
    }
    private sealed record Report(string Tag, string Name, string Nonce, string Epoch, int Width, int Height, string Status);
    private sealed record NativeState(LogicalRect Bounds, bool Visible);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_translate_coordinates(nint source, nint destination, int x, int y, out int resultX, out int resultY);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_allocated_width(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_allocated_height(nint widget);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nuint webkit_web_view_get_type();
}
