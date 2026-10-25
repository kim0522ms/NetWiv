using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static class MacHistoryChecks
{
    internal static int Run()
    {
        var sources = new ConcurrentDictionary<string, HistoryPageSource>();
        var mainPages = new HistoryPageSource("history-main");
        var childPages = new HistoryPageSource("history-child");
        sources[DesktopWindow.GetPrimaryWebViewId("history")] = mainPages;
        sources["history-child"] = childPages;
        var backend = new MacOSDesktopBackend();
        MacOSWindowHost? nativeMain = null;
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        builder.Endpoints.Add("history-probe", MacIpcJson.Default.String, MacIpcJson.Default.String, (value, context, _) =>
        {
            string[] fields = value.Split('|');
            if (fields.Length != 3 || context.WindowId != "history" || context.Origin.Scheme != "netwiv" || context.Origin.Host != "app"
                || context.Origin.AbsolutePath != fields[1]
                || !sources.TryGetValue(context.WebViewId, out HistoryPageSource? source))
                throw new InvalidOperationException("History probe lost its native view/document provenance.");
            if (!source.Reports.Writer.TryWrite(new HistoryProbe(fields[0], fields[1], fields[2])))
                throw new InvalidOperationException("Unexpected history probe overflow.");
            return ValueTask.FromResult(value);
        });
        builder.Permissions.AllowLocal("history-probe");
        using DesktopApplication app = builder.Build();
        Task? work = null;
        try { app.Run(session => { work = CheckAsync(session); return new ValueTask(work); }); }
        finally { if (work is not null) work.GetAwaiter().GetResult(); }
        if (work is null) throw new InvalidOperationException("The history fixture did not start.");
        if (nativeMain is null || nativeMain.HasCallbackRoot || nativeMain.PendingResourceCount != 0)
            throw new InvalidOperationException("History/zoom retained native owners after stop.");
        Console.WriteLine("PASS: actual WK main/child history, reload, stopped provisional navigation, surviving document observed after late handler return and isolated zoom");
        return 0;

        async Task CheckAsync(DesktopSession session)
        {
            try
            {
                DesktopWindow main = await session.CreateWindowAsync(new WindowOptions { Id = "history", InitiallyFocused = false, Visible = false }, mainPages.Options());
                nativeMain = (MacOSWindowHost)main.Host;
                await ExerciseNativeHistory(main.WebView, mainPages, session.LocalAssetBase, 1.25);
                HistoryProbe mainDocument = await ProbeHistory(main.WebView, mainPages, "b.html");
                WebViewSnapshot beforeChild = await main.WebView.GetSnapshotAsync();
                DesktopWebView child = await main.CreateWebViewAsync("history-child", childPages.Options(), new LogicalRect(10, 10, 320, 240));
                await ExerciseNativeHistory(child, childPages, session.LocalAssetBase, 1.5);
                WebViewSnapshot afterChild = await main.WebView.GetSnapshotAsync();
                if (beforeChild != afterChild || (await ProbeHistory(main.WebView, mainPages, "b.html")).Document != mainDocument.Document)
                    throw new InvalidOperationException("Child history/zoom changed its primary view.");
                await child.CloseAsync();
                await RejectClosedHistory(() => child.ReloadAsync());
                await RejectClosedHistory(() => child.StopAsync());
                await RejectClosedHistory(() => child.GoBackAsync());
                await RejectClosedHistory(() => child.GoForwardAsync());
                await RejectClosedHistory(() => child.SetZoomAsync(1));
                await ProbeHistory(main.WebView, mainPages, "b.html");
                await main.CloseAsync();
                await RejectClosedHistory(() => main.WebView.StopAsync());
                if (session.Windows.Count != 0)
                    throw new InvalidOperationException("History/zoom retained a closed native owner.");
            }
            finally
            {
                mainPages.ReleaseHeld.TrySetResult(); childPages.ReleaseHeld.TrySetResult();
                await session.StopAsync();
            }
        }
    }

    private static async Task ExerciseNativeHistory(DesktopWebView view, HistoryPageSource pages, Uri localBase, double zoom)
    {
        var capabilities = await view.GetCapabilitiesAsync();
        if ((capabilities & (WebViewCapabilities.History | WebViewCapabilities.Zoom)) != (WebViewCapabilities.History | WebViewCapabilities.Zoom))
            throw new InvalidOperationException("Native history/zoom capability was missing.");
        await ProbeHistory(view, pages, "a.html");
        WebViewSnapshot initial = await SettledHistory(view, pages, "a.html");
        AssertHistoryAvailability(initial, back: false, forward: false);
        await view.GoBackAsync(); await view.GoForwardAsync();
        if (await view.GetSnapshotAsync() != initial)
            throw new InvalidOperationException("Unavailable history navigation changed the native state.");
        CancellationToken firstDocument = view.DocumentLifetime;
        await view.NavigateAsync(new Uri(localBase, pages.Path("b.html")));
        await ProbeHistory(view, pages, "b.html");
        AssertHistoryAvailability(await SettledHistory(view, pages, "b.html"), back: true, forward: false);
        if (!firstDocument.IsCancellationRequested || initial.Source!.AbsolutePath != pages.Path("a.html") || initial.CanGoBack)
            throw new InvalidOperationException("Navigation retained old authority or mutated a previous readonly snapshot.");
        await view.GoBackAsync();
        await ProbeHistory(view, pages, "a.html");
        AssertHistoryAvailability(await SettledHistory(view, pages, "a.html"), back: false, forward: true);
        await view.GoForwardAsync();
        HistoryProbe beforeReload = await ProbeHistory(view, pages, "b.html");
        AssertHistoryAvailability(await SettledHistory(view, pages, "b.html"), back: true, forward: false);
        int requests = pages.DocumentRequests;
        await view.ReloadAsync();
        HistoryProbe afterReload = await ProbeHistory(view, pages, "b.html", beforeReload.Document);
        if (afterReload.Document == beforeReload.Document || pages.DocumentRequests <= requests)
            throw new InvalidOperationException("Reload did not fetch and activate a new document.");
        AssertHistoryAvailability(await SettledHistory(view, pages, "b.html"), back: true, forward: false);

        // Keep the main-frame response deferred. Stop must finish the provisional
        // navigation and preserve a usable surviving document before it is released.
        await view.NavigateAsync(new Uri(localBase, pages.Path("held.html")));
        await pages.HeldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (!(await view.GetSnapshotAsync()).Loading) throw new InvalidOperationException("The held navigation was never loading.");
        using (var cancelledStop = new CancellationTokenSource())
        {
            cancelledStop.Cancel();
            try { await view.StopAsync(cancelledStop.Token); throw new InvalidOperationException("Cancelled Stop reached the native navigation."); }
            catch (OperationCanceledException) { }
            if (!(await view.GetSnapshotAsync()).Loading || pages.HeldCancelled.Task.IsCompleted)
                throw new InvalidOperationException("A cancelled Stop terminated the native provisional request.");
        }
        await view.StopAsync();
        HistoryProbe stopped = await ProbeHistory(view, pages, "b.html");
        AssertHistoryAvailability(await SettledHistory(view, pages, "b.html"), back: true, forward: false);
        if (stopped.Document != afterReload.Document || view.DocumentLifetime.IsCancellationRequested)
            throw new InvalidOperationException("Stopping failed to preserve the surviving committed document and its valid authority.");
        await pages.HeldCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        pages.ReleaseHeld.TrySetResult();
        await pages.HeldReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if ((await ProbeHistory(view, pages, "b.html")).Document != stopped.Document)
            throw new InvalidOperationException("A late stopped response replaced the recovered document.");

        WebViewSnapshot beforeZoom = await view.GetSnapshotAsync();
        await view.SetZoomAsync(zoom);
        AssertHistoryZoom(await view.GetSnapshotAsync(), zoom);
        if (beforeZoom.ZoomFactor != 1) throw new InvalidOperationException("Native zoom snapshot was not independent.");
        foreach (double invalid in new[] { 0d, -1, double.NaN, double.PositiveInfinity })
        {
            try { await view.SetZoomAsync(invalid); throw new InvalidOperationException("Invalid native zoom was accepted."); }
            catch (ArgumentOutOfRangeException) { }
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var stable = await view.GetSnapshotAsync();
        var stableRequests = pages.DocumentRequests;
        foreach (Func<ValueTask> operation in new Func<ValueTask>[]
        {
            () => view.ReloadAsync(canceled.Token), () => view.GoBackAsync(canceled.Token),
            () => view.GoForwardAsync(canceled.Token), () => view.NavigateAsync(new Uri(localBase, pages.Path("a.html")), canceled.Token)
        })
        {
            try { await operation(); throw new InvalidOperationException("Cancelled history operation reached the native view."); }
            catch (OperationCanceledException) { }
        }
        if (await view.GetSnapshotAsync() != stable || pages.DocumentRequests != stableRequests
            || (await ProbeHistory(view, pages, "b.html")).Document != stopped.Document)
            throw new InvalidOperationException("Cancelled history changed the committed document or its native state.");
        try { await view.SetZoomAsync(2, canceled.Token); throw new InvalidOperationException("Canceled zoom reached the native view."); }
        catch (OperationCanceledException) { }
        ValueTask revoked = await view.Dispatcher.InvokeAsync(() =>
        {
            bool current = true;
            using var scope = UiExecutionContext.Constrain(() => current, CancellationToken.None);
            ValueTask pending = view.SetZoomAsync(2);
            current = false;
            return pending;
        });
        try { await revoked; throw new InvalidOperationException("Revoked zoom reached the native view."); }
        catch (OperationCanceledException) { }
        AssertHistoryZoom(await view.GetSnapshotAsync(), zoom);
    }

    private static void AssertHistoryZoom(WebViewSnapshot snapshot, double expected)
    {
        if (Math.Abs(snapshot.ZoomFactor - expected) > 0.0001) throw new InvalidOperationException("Native zoom query did not match the applied factor.");
    }

    private static void AssertHistoryAvailability(WebViewSnapshot snapshot, bool back, bool forward)
    {
        if (snapshot.CanGoBack != back || snapshot.CanGoForward != forward)
            throw new InvalidOperationException("Native history availability did not match the committed entries.");
    }

    private static async Task<WebViewSnapshot> SettledHistory(DesktopWebView view, HistoryPageSource pages, string page)
    {
        var deadline = Stopwatch.StartNew();
        do
        {
            WebViewSnapshot snapshot = await view.GetSnapshotAsync();
            if (!snapshot.Loading && snapshot.Source?.AbsolutePath == pages.Path(page)) return snapshot;
            await Task.Delay(20);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(10));
        throw new InvalidOperationException("Native navigation state did not settle on " + pages.Path(page) + ".");
    }

    private static async Task<HistoryProbe> ProbeHistory(DesktopWebView view, HistoryPageSource pages, string page, string? previousDocument = null)
    {
        string tag = Guid.NewGuid().ToString("N");
        var deadline = Stopwatch.StartNew();
        do
        {
            // Native history calls admit navigation before WK finishes committing.
            // Retry only this idempotent, bounded exact-document readiness probe.
            try { await view.EvaluateAsync("void window.historyProbe?.('" + tag + "');"); }
            catch (InvalidOperationException error) when (!view.IsClosed && error.Message == "The WebView has no initialized document.") { }
            catch (OperationCanceledException) when (!view.IsClosed) { }
            await Task.Delay(40);
            while (pages.Reports.Reader.TryRead(out HistoryProbe? report))
                if (report.Tag == tag && report.Path == pages.Path(page) && Guid.TryParse(report.Document, out _)
                    && report.Document != previousDocument) return report;
        } while (deadline.Elapsed < TimeSpan.FromSeconds(10));
        throw new InvalidOperationException("The active document bridge did not answer on " + pages.Path(page) + ".");
    }

    private static async Task RejectClosedHistory(Func<ValueTask> operation)
    {
        try { await operation(); }
        catch (ObjectDisposedException) { return; }
        throw new InvalidOperationException("A closed history/zoom view admitted native work.");
    }

    private sealed record HistoryProbe(string Tag, string Path, string Document);

    private sealed class HistoryPageSource(string area)
    {
        internal readonly Channel<HistoryProbe> Reports = Channel.CreateBounded<HistoryProbe>(64);
        internal readonly TaskCompletionSource HeldStarted = Signal(), ReleaseHeld = Signal(), HeldReturned = Signal(), HeldCancelled = Signal();
        internal int DocumentRequests;
        internal string Path(string page) => "/" + area + "/" + page;
        internal WebViewOptions Options() => new() { Context = new BrowserContextOptions { Ephemeral = true }, LocalPath = Path("a.html")[1..], ResourceHandler = Resource };
        private async ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken token)
        {
            if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return new(200, "text/javascript", MacIpcAssets.Sdk);
            if (MacIpcAssets.Modules.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return new(200, "text/javascript", module);
            if (request.Uri.AbsolutePath == Path("held.html"))
            {
                HeldStarted.TrySetResult();
                using var cancelled = token.Register(() => HeldCancelled.TrySetResult());
                // Deliberately ignore cancellation to exercise ownership of a late
                // handler response after WebKit has stopped this request.
                await ReleaseHeld.Task;
                HeldReturned.TrySetResult();
            }
            if (request.Uri.AbsolutePath != Path("a.html") && request.Uri.AbsolutePath != Path("b.html") && request.Uri.AbsolutePath != Path("held.html"))
                return new(404, "text/plain", ReadOnlyMemory<byte>.Empty);
            Interlocked.Increment(ref DocumentRequests);
            const string html = "<!doctype html><title>Owned history document</title><script type=module>"
                + "import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';"
                + "const documentToken=crypto.randomUUID();window.historyProbe=async tag=>{const c=await connectDesktopClient();"
                + "try{await c.invoke(defineEndpoint('history-probe'),tag+'|'+location.pathname+'|'+documentToken);}finally{c.dispose();}};"
                + "void window.historyProbe('ready');</script>";
            return new(200, "text/html", Encoding.UTF8.GetBytes(html), [new("Cache-Control", "no-store")]);
        }
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
