using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;
using System.Text;
using System.Threading.Channels;

internal static class MacFocusSmoke
{
    internal static int Run(bool requireActive)
    {
        var backend = new MacOSDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        var activeUnavailable = false;
        var reports = Channel.CreateBounded<(string Stage, string View, string Window)>(16);
        builder.Endpoints.Add("focus-report", SmokeJson.Default.String, SmokeJson.Default.Boolean, (stage, context, _) =>
        {
            Assert(reports.Writer.TryWrite((stage, context.WebViewId, context.WindowId)));
            return ValueTask.FromResult(true);
        });
        builder.Permissions.AllowLocal("focus-report");
        using var app = builder.Build();
        Task? startup = null;
        app.Run(session => { startup = Check(session); return new ValueTask(startup); });
        (startup ?? throw new InvalidOperationException("The focus fixture did not start.")).GetAwaiter().GetResult();
        if (activeUnavailable)
        {
            Console.Error.WriteLine("UNAVAILABLE: the macOS session did not grant foreground activation; positive focus acceptance was not established.");
            return 2;
        }
        if (!requireActive) Console.WriteLine("UNVERIFIED: active-session foreground acquisition and browser keyboard entry");
        return 0;

        async Task Check(DesktopSession session)
        {
            var first = await session.CreateWindowAsync(new WindowOptions { Id = "policy", InitiallyFocused = false }, Options());
            if (requireActive) await Report("ready", first.WebView);
            var second = await session.CreateWindowAsync(new WindowOptions { Id = "target", InitiallyFocused = false, Focusable = false }, Options());
            if (requireActive) await Report("ready", second.WebView);
            try
            {
                var snapshot = await first.GetSnapshotAsync();
                Assert(snapshot.Visible && !snapshot.Focused && snapshot.Focusable == true && snapshot.Enabled);
                await first.SetFocusableAsync(false);
                snapshot = await first.GetSnapshotAsync();
                Assert(snapshot.Focusable == false && snapshot.Enabled);
                await Reject<InvalidOperationException>(() => first.FocusAsync());
                await Reject<InvalidOperationException>(() => first.WebView.FocusAsync());
                await Reject<NotSupportedException>(() => first.SetStateAsync(WindowState.Fullscreen));
                await first.SetEnabledAsync(false);
                await first.SetFocusableAsync(true);
                snapshot = await first.GetSnapshotAsync();
                Assert(snapshot.Focusable == true && !snapshot.Enabled);
                await Reject<InvalidOperationException>(() => first.FocusAsync());
                await Reject<NotSupportedException>(() => first.SetStateAsync(WindowState.Fullscreen));
                await first.SetEnabledAsync(true);
                await first.SetVisibleAsync(false);
                await Reject<InvalidOperationException>(() => first.FocusAsync());
                await Reject<InvalidOperationException>(() => first.WebView.FocusAsync(WebViewFocusDirection.Next));
                await Reject<InvalidOperationException>(() => first.WebView.FocusAsync(WebViewFocusDirection.Previous));
                var child = await first.CreateWebViewAsync("child", Options(), new LogicalRect(0, 0, 120, 90), initiallyFocused: true);
                if (requireActive) await Report("ready", child);
                Assert((await child.GetInputCapabilitiesAsync()).HasFlag(WebViewInputCapabilities.FocusTraversal | WebViewInputCapabilities.NativeFileDrop | WebViewInputCapabilities.DisableExternalDrop));
                await Reject<InvalidOperationException>(() => child.FocusAsync());
                await child.ReparentAsync(second, new LogicalRect(0, 0, 120, 90));
                Assert(ReferenceEquals(child.Parent, second));
                await Reject<InvalidOperationException>(() => child.FocusAsync());
                await Reject<InvalidOperationException>(() => child.FocusAsync(WebViewFocusDirection.Next));
                await child.SetExternalDropModeAsync(ExternalDropMode.Disabled);
                await child.SetExternalDropModeAsync(ExternalDropMode.NativeFiles);
                await child.SetExternalDropModeAsync(ExternalDropMode.Browser);
                await second.SetFocusableAsync(true);
                Assert((await second.GetSnapshotAsync()).Enabled);
                await Reject<NotSupportedException>(async () =>
                {
                    await session.CreateWindowAsync(new WindowOptions { Id = "nonactivating-fullscreen", InitiallyFocused = false, State = WindowState.Fullscreen }, Options());
                });
                Console.WriteLine("PASS: managed AppKit initial policy, focus rejection, enabled independence and current child parent");
                if (requireActive)
                {
                    try { await second.FocusAsync(); }
                    catch (InvalidOperationException) { activeUnavailable = true; }
                    if (!activeUnavailable)
                    {
                        Assert((await second.GetSnapshotAsync()).Focused);
                        await second.WebView.FocusAsync();
                        await Inspect(second.WebView, focused: true);
                        await child.FocusAsync();
                        await Inspect(child, focused: true);
                        await Inspect(second.WebView, focused: false);
                        Console.WriteLine("PASS: active-session window activation, main document focus and selected current-child document focus");
                    }
                }
            }
            finally
            {
                await second.CloseAsync();
                await first.CloseAsync();
                await session.StopAsync();
            }
        }
        async Task Report(string stage, DesktopWebView view)
        {
            var value = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert(value.Stage == stage && value.View == view.Id && value.Window == view.Parent.Id);
        }
        async Task Inspect(DesktopWebView view, bool focused)
        {
            await view.EvaluateAsync("this.__NETWIV_DESKTOP__.postMessage(JSON.stringify({version:1,type:'invoke',id:'" + Guid.NewGuid().ToString("N")
                + "',endpoint:'focus-report',args:'focused:'+document.hasFocus()}));");
            await Report("focused:" + (focused ? "true" : "false"), view);
        }
    }

    private static WebViewOptions Options() => new()
    {
        Context = new BrowserContextOptions { Ephemeral = true },
        ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("""
            <!doctype html><title>Synthetic focus</title><input aria-label='Synthetic focus'><script>
            (async()=>{while(!this.__NETWIV_DESKTOP__)await new Promise(r=>setTimeout(r,5));
            this.__NETWIV_DESKTOP__.postMessage(JSON.stringify({version:1,type:'invoke',id:'ready',endpoint:'focus-report',args:'ready'}));})();
            </script>
            """)))
    };

    private static async ValueTask Reject<T>(Func<ValueTask> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected focus-policy rejection: " + typeof(T).Name);
    }
    private static void Assert(bool condition) { if (!condition) throw new InvalidOperationException("Synthetic focus policy assertion failed."); }
}
