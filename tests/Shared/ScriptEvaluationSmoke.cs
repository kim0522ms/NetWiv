using System.Text.Json;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;

internal static class ScriptEvaluationSmoke
{
    internal static int RunPolicies(IDesktopBackend backend)
    {
        using var app = DesktopApplication.CreateBuilder(backend).Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        Task? work = null;
        app.Run(session => new ValueTask(work = CheckAsync(session)));
        (work ?? throw new InvalidOperationException("Policy fixture did not start.")).GetAwaiter().GetResult();
        Console.WriteLine("PASS native main and child WebView page script policies and independent programmatic zoom");
        return 0;

        async Task CheckAsync(DesktopSession session)
        {
            try
            {
                var assets = AssetBundle.FromFiles([
                    new("index.html", "<!doctype html><script src='/policy.js'></script><title>policy</title>"u8.ToArray()),
                    new("policy.js", "window.inlineRan=true;"u8.ToArray())
                ]);
                var options = new WebViewOptions { ResourceHandler = assets.HandleAsync, JavaScriptEnabled = true,
                    ZoomHotkeysEnabled = true, DevTools = !OperatingSystem.IsMacOS() || OperatingSystem.IsMacOSVersionAtLeast(13, 3) };
                var window = await session.CreateWindowAsync(new WindowOptions { Visible = false }, options);
                await Ready(window.WebView, "policy", timeout.Token);
                await RejectWebKitOverrides(session, window, options, timeout.Token);
                var child = await window.CreateWebViewAsync("policy-off", options with
                    { JavaScriptEnabled = false, ZoomHotkeysEnabled = false, DevTools = false }, new LogicalRect(0, 0, 200, 160));
                await Ready(child, "policy", timeout.Token);
                foreach (var view in new[] { child, window.WebView })
                {
                    var enabled = (await view.EvaluateScriptAsync("window.inlineRan === true", timeout.Token)).GetBoolean();
                    if (enabled != (view == window.WebView)) throw new InvalidOperationException($"Page script ran={enabled}, expected={view == window.WebView}.");
                }
                await child.SetZoomAsync(1.25);
                if ((await child.GetSnapshotAsync()).ZoomFactor != 1.25 || (await window.WebView.GetSnapshotAsync()).ZoomFactor != 1)
                    throw new InvalidOperationException("Disabling zoom keys affected programmatic zoom or the other view.");
            }
            finally { await session.StopAsync(); }
        }
    }

    private static async Task RejectWebKitOverrides(DesktopSession session, DesktopWindow window,
        WebViewOptions options, CancellationToken token)
    {
        BrowserContextOptions[] unsupported =
        [
            new() { AdditionalBrowserArguments = ["--user-agent=unexpected"] },
            new() { GeneralAutofillEnabled = true },
            new() { GeneralAutofillEnabled = false }
        ];
        foreach (var context in unsupported)
        {
            var invalid = options with { Context = context };
            try
            {
                await session.CreateWindowAsync(new WindowOptions { Id = "policy-rejected", Visible = false }, invalid, token);
                throw new InvalidOperationException("WebKit silently accepted an unsupported browser policy.");
            }
            catch (NotSupportedException) { }
            try
            {
                await window.CreateWebViewAsync("policy-off", invalid, new LogicalRect(0, 0, 200, 160), token);
                throw new InvalidOperationException("A WebKit child silently accepted an unsupported browser policy.");
            }
            catch (NotSupportedException) { }
        }
        if (session.Windows.Count != 1) throw new InvalidOperationException("A rejected browser policy left a window registered.");
    }

    internal static int Run(IDesktopBackend backend)
    {
        using var app = DesktopApplication.CreateBuilder(backend).Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Task<JsonElement>? shutdown = null;
        app.Run(async session =>
        {
            var assets = AssetBundle.FromFiles([
                new("index.html", "<!doctype html><title>first</title><script>window.inlineRan=true</script>"u8.ToArray()),
                new("next.html", "<!doctype html><title>next</title>"u8.ToArray())
            ]);
            var options = new WebViewOptions { ResourceHandler = assets.HandleAsync };
            var window = await session.CreateWindowAsync(new WindowOptions { Visible = false }, options);
            var main = window.WebView;
            await Ready(main, "first", timeout.Token);
            Task<JsonElement> Eval(string expression) => main.EvaluateScriptAsync(expression, timeout.Token);
            var result = await Eval("[1+2, 'text', true, null, typeof window.inlineRan]");
            if (result.GetRawText() != "[3,\"text\",true,null,\"undefined\"]" || (await Eval("undefined")).ValueKind != JsonValueKind.Null)
                throw new InvalidOperationException("Strict CSP or JSON conversion failed.");
            var delayed = Eval("new Promise(resolve => window.releaseAnswer=resolve)");
            await WaitFor(main, "typeof window.releaseAnswer === 'function'", timeout.Token);
            if (!(await Eval("(window.releaseAnswer({answer:42}),true)")).GetBoolean() || (await delayed).GetProperty("answer").GetInt32() != 42)
                throw new InvalidOperationException("Concurrent promises lost a result.");
            await Error("(() => {throw new RangeError('sync marker')})()", "RangeError", "sync marker");
            await Error("Promise.reject(new TypeError('async marker'))", "TypeError", "async marker");
            await Error("(() => {const x = {}; x.self=x; return x})()", "TypeError");
            await Error("1n", "TypeError");
            await Error("'x'.repeat(1048576)", "RangeError");
            await Error("1 +", "JavaScriptEvaluationError");
            Console.WriteLine("PASS script values, promises, strict CSP, exceptions, malformed syntax and serialization");

            using var caller = new CancellationTokenSource();
            var canceled = main.EvaluateScriptAsync("new Promise(resolve => window.finishLate=resolve)", caller.Token);
            await WaitFor(main, "typeof window.finishLate === 'function'", timeout.Token);
            caller.Cancel();
            await Canceled(canceled);
            await main.EvaluateAsync("window.finishLate(99);");
            if ((await Eval("21*2")).GetInt32() != 42) throw new InvalidOperationException("Late script result leaked.");

            var child = await window.CreateWebViewAsync("child", options, new LogicalRect(0, 0, 200, 160));
            await Ready(child, "first", timeout.Token);
            var childPending = await StartPending(child, timeout.Token);
            if (!(await Eval("typeof window.started === 'undefined'")).GetBoolean())
                throw new InvalidOperationException("Child script ran in the main view.");
            await child.CloseAsync();
            await Canceled(childPending);
            var pending = await StartPending(main, timeout.Token);
            await main.NavigateAsync(new Uri(session.LocalAssetBase, "next.html"));
            await Canceled(pending);
            await Ready(main, "next", timeout.Token);
            pending = await StartPending(main, timeout.Token);
            await main.EvaluateAsync("location.reload();");
            await Canceled(pending);
            await Ready(main, "next", timeout.Token);
            pending = await StartPending(main, timeout.Token);
            await main.EvaluateAsync("history.back();");
            await Canceled(pending);
            await Ready(main, "first", timeout.Token);
            shutdown = await StartPending(main, timeout.Token);
            await session.StopAsync();

            async Task Error(string expression, string name, string? marker = null)
            {
                try { await Eval(expression); }
                catch (JavaScriptException error) when (error.Name == name &&
                    (marker is null || error.Message.Contains(marker, StringComparison.Ordinal))) { return; }
                throw new InvalidOperationException($"Expected JavaScript error {name}.");
            }
        });
        Canceled(shutdown ?? throw new InvalidOperationException("Shutdown check did not start.")).GetAwaiter().GetResult();
        Console.WriteLine("PASS caller cancellation, child close, navigation, reload, history return and shutdown");
        return 0;
    }

    private static async Task<Task<JsonElement>> StartPending(DesktopWebView view, CancellationToken token)
    {
        var pending = view.EvaluateScriptAsync("new Promise(() => {window.started=true})", token);
        await WaitFor(view, "window.started === true", token);
        return pending;
    }

    internal static Task Ready(DesktopWebView view, string title, CancellationToken token) =>
        WaitFor(view, $"document.title === '{title}' && document.readyState === 'complete'", token);

    private static async Task WaitFor(DesktopWebView view, string expression, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { if ((await view.EvaluateScriptAsync(expression, token)).ValueKind == JsonValueKind.True) return; }
            catch (InvalidOperationException) when (!view.IsClosed) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            await Task.Delay(25, token);
        }
    }

    private static async Task Canceled(Task<JsonElement> task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (OperationCanceledException) when (task.IsCanceled) { return; }
        throw new InvalidOperationException("A retired evaluation returned a value.");
    }
}
