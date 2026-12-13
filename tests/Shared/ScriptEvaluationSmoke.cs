using System.Text.Json;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;

internal static class ScriptEvaluationSmoke
{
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
            var delayed = Eval("new Promise(resolve => setTimeout(() => resolve({answer:42}), 150))");
            if (!(await Eval("Promise.resolve(true)")).GetBoolean() || (await delayed).GetProperty("answer").GetInt32() != 42)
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
