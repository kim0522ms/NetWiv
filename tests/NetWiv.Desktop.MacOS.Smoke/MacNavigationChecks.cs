using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

/// <summary>Real WK custom-scheme failure and document authority checks on fixture-owned views.</summary>
internal static class MacNavigationChecks
{
    internal static int Run()
    {
        var mainPages = new Pages("main");
        var childPages = new Pages("child");
        var initialMainPages = new Pages("initial-main");
        var initialChildPages = new Pages("initial-child");
        Pages[] allPages = [mainPages, childPages, initialMainPages, initialChildPages];
        var sources = new Dictionary<string, Pages>(StringComparer.Ordinal)
        {
            [DesktopWindow.GetPrimaryWebViewId("navigation")] = mainPages,
            ["navigation-child"] = childPages
        };
        var nativeHosts = new List<MacOSWindowHost>();
        var builder = DesktopApplication.CreateBuilder(new MacOSDesktopBackend());
        builder.ExitOnLastWindowClose = false;
        builder.Endpoints.Add("navigation-authority", MacIpcJson.Default.String, MacIpcJson.Default.String,
            (value, _, _) => ValueTask.FromResult(value));
        builder.Endpoints.Add("navigation-probe", MacIpcJson.Default.String, MacIpcJson.Default.String, (value, context, cancellation) =>
        {
            string[] fields = value.Split('|');
            if (fields.Length != 5 || context.WindowId != "navigation" || context.Origin.Scheme != "netwiv"
                || context.Origin.Host != "app" || context.Origin.AbsolutePath != fields[1]
                || fields[3] != context.DocumentEpoch || !Guid.TryParseExact(fields[2], "N", out _)
                || fields[4].Length != 64 || fields[4].Any(character => !char.IsAsciiHexDigit(character))
                || !sources.TryGetValue(context.WebViewId, out Pages? source)
                || !fields[1].StartsWith("/" + source.Name + "/", StringComparison.Ordinal))
                throw new InvalidOperationException("Navigation probe lost its exact native view/document source.");
            if (!source.Reports.Writer.TryWrite(new(fields[0], fields[1], fields[2], fields[3], fields[4])))
                throw new InvalidOperationException("Navigation probes exceeded the fixture bound.");
            return ValueTask.FromResult(value);
        });
        builder.Permissions.AllowLocal("navigation-authority");
        builder.Permissions.AllowLocal("navigation-probe");
        using var app = builder.Build();
        Task? work = null;
        try { app.Run(session => { work = Exercise(session); return new ValueTask(work); }); }
        finally { if (work is not null) work.GetAwaiter().GetResult(); }
        Require(work is not null, "The navigation fixture did not start.");
        Require(nativeHosts.Count == 2 && nativeHosts.All(host => !host.HasCallbackRoot && host.PendingResourceCount == 0),
            "Navigation failures retained primary native callbacks or resource tasks after shutdown.");
        Console.WriteLine("PASS: actual WK main/child custom resource failure, surviving authority, new committed authority, initial failure closure and cancelled late handler cleanup");
        return 0;

        async Task Exercise(DesktopSession session)
        {
            try
            {
                var main = await session.CreateWindowAsync(new() { Id = "navigation", Visible = false, InitiallyFocused = false }, mainPages.Options());
                nativeHosts.Add((MacOSWindowHost)main.Host);
                Report firstMain = await Probe(main.WebView, mainPages, "first.html");
                var child = await main.CreateWebViewAsync("navigation-child", childPages.Options(), new(0, 0, 300, 180));
                Report firstChild = await Probe(child, childPages, "first.html");
                foreach (var (view, pages, before) in new[] { (main.WebView, mainPages, firstMain), (child, childPages, firstChild) })
                {
                    DesktopWebView other = ReferenceEquals(view, child) ? main.WebView : child;
                    Pages otherPages = ReferenceEquals(view, child) ? mainPages : childPages;
                    Report isolatedBefore = await Probe(other, otherPages, ReferenceEquals(view, child) ? "second.html" : "first.html");
                    CancellationToken previous = view.DocumentLifetime;
                    using (var cancelled = new CancellationTokenSource())
                    {
                        cancelled.Cancel();
                        try
                        {
                            await view.NavigateAsync(new Uri(session.LocalAssetBase, pages.Path("fail.html")), cancelled.Token);
                            throw new InvalidOperationException("Pre-cancelled navigation reached native admission.");
                        }
                        catch (OperationCanceledException) { }
                    }
                    Require(!pages.Failure.Started.Task.IsCompleted, "Pre-cancelled navigation started its custom resource.");
                    await view.NavigateAsync(new Uri(session.LocalAssetBase, pages.Path("fail.html")));
                    await pages.Failure.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Require((await view.GetSnapshotAsync()).Loading, "The owned failed navigation did not enter native loading.");
                    pages.Failure.Release.TrySetResult();
                    await pages.Failure.Returned.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Until(() => ValueTask.FromResult(pages.Failure.Cancellation.IsCancellationRequested),
                        "The failed scheme task did not reach native cancellation/retirement.");
                    await Settled(view, pages.Path("first.html"));
                    Report recovered = await Probe(view, pages, "first.html");
                    Require(recovered.Nonce == before.Nonce && view.IsDocumentCurrent(recovered.Epoch)
                        && !view.DocumentLifetime.IsCancellationRequested, "The failed provisional load lost its surviving authenticated document.");
                    Require(!previous.IsCancellationRequested, "A failed provisional load retired the surviving document lifetime.");
                    RequireSameDocument(before, recovered);
                    await view.NavigateAsync(new Uri(session.LocalAssetBase, pages.Path("stop.html")));
                    await pages.Stopped.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await view.StopAsync();
                    await Until(() => ValueTask.FromResult(pages.Stopped.Cancellation.IsCancellationRequested),
                        "Explicit Stop did not retire its held native resource.");
                    RequireSameDocument(recovered, await Probe(view, pages, "first.html"));
                    Require(!previous.IsCancellationRequested, "Explicit Stop retired the surviving document lifetime.");
                    pages.Stopped.Release.TrySetResult();
                    await pages.Stopped.Returned.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    RequireSameDocument(recovered, await Probe(view, pages, "first.html"));
                    RequireSameDocument(isolatedBefore, await Probe(other, otherPages, isolatedBefore.Path.Split('/')[^1]));

                    CancellationToken surviving = view.DocumentLifetime;
                    await view.NavigateAsync(new Uri(session.LocalAssetBase, pages.Path("second.html")));
                    Report committed = await Probe(view, pages, "second.html");
                    await Settled(view, pages.Path("second.html"));
                    Require(surviving.IsCancellationRequested && committed.Nonce != recovered.Nonce
                        && committed.Epoch != recovered.Epoch && committed.Capability != recovered.Capability
                        && view.IsDocumentCurrent(committed.Epoch) && !view.IsDocumentCurrent(recovered.Epoch),
                        "A replacement commit retained old DOM or authority.");
                    RequireSameDocument(isolatedBefore, await Probe(other, otherPages, isolatedBefore.Path.Split('/')[^1]));
                }

                var rejected = await session.CreateWindowAsync(new() { Id = "initial-failure", Visible = false, InitiallyFocused = false },
                    initialMainPages.Options("fail.html"));
                nativeHosts.Add((MacOSWindowHost)rejected.Host);
                await initialMainPages.Failure.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                initialMainPages.Failure.Release.TrySetResult();
                await Until(() => ValueTask.FromResult(rejected.IsClosed), "Initial unauthenticated WK navigation failure did not close its window.");
                Require(rejected.Lifetime.IsCancellationRequested && session.Windows.All(window => window.Id != rejected.Id),
                    "Initial failure retained its window lifetime or registry entry.");

                var rejectedChild = await main.CreateWebViewAsync("navigation-initial-child", initialChildPages.Options("fail.html"), new(0, 0, 120, 90));
                await initialChildPages.Failure.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                initialChildPages.Failure.Release.TrySetResult();
                await Until(() => ValueTask.FromResult(rejectedChild.IsClosed), "Initial unauthenticated WK child failure did not close its view.");
                Require(rejectedChild.Lifetime.IsCancellationRequested, "Initial child failure retained its lifetime.");
                try { session.GetWebView(rejectedChild.Id); throw new InvalidOperationException("Initial child failure retained its registry entry."); }
                catch (KeyNotFoundException) { }
                Report survivingMain = await Probe(main.WebView, mainPages, "second.html");
                await Probe(child, childPages, "second.html");

                await CloseWithLateHandler(child, childPages, session.LocalAssetBase);
                RequireSameDocument(survivingMain, await Probe(main.WebView, mainPages, "second.html"));
                await CloseWithLateHandler(main.WebView, mainPages, session.LocalAssetBase);
                Require(session.Windows.Count == 0, "Navigation cleanup retained a closed native owner.");
            }
            finally
            {
                foreach (var pages in allPages) { pages.Failure.Release.TrySetResult(); pages.Late.Release.TrySetResult(); pages.Stopped.Release.TrySetResult(); }
                await session.StopAsync();
            }
        }
    }

    private static async Task CloseWithLateHandler(DesktopWebView view, Pages pages, Uri localBase)
    {
        CancellationToken document = view.DocumentLifetime;
        await view.NavigateAsync(new Uri(localBase, pages.Path("late.html")));
        await pages.Late.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (view.IsPrimary) await view.Parent.CloseAsync();
        else await view.CloseAsync();
        await Until(() => ValueTask.FromResult(pages.Late.Cancellation.IsCancellationRequested), "Closing the view did not cancel its held scheme task.");
        Require(view.IsClosed && view.Lifetime.IsCancellationRequested && document.IsCancellationRequested,
            "Closed WK view retained document or native ownership authority.");
        pages.Late.Release.TrySetResult();
        await pages.Late.Returned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Require(view.IsClosed, "A late handler return reopened its closed WK owner.");
        // Returned marks handler completion, not consumption of its rejected response.
        // Primary PendingResourceCount/HasCallbackRoot are checked after native stop.
    }

    private static void RequireSameDocument(Report expected, Report observed) => Require(expected.Path == observed.Path
        && expected.Nonce == observed.Nonce && expected.Epoch == observed.Epoch && expected.Capability == observed.Capability,
        "Another WK view's navigation changed this document's authority.");

    private static async Task<Report> Probe(DesktopWebView view, Pages pages, string file)
    {
        string tag = Guid.NewGuid().ToString("N");
        var elapsed = Stopwatch.StartNew();
        do
        {
            try { await view.EvaluateAsync("void window.navigationProbe?.('" + tag + "');"); }
            catch (OperationCanceledException) when (!view.IsClosed) { }
            await Task.Delay(30);
            while (pages.Reports.Reader.TryRead(out Report? report))
                if (report.Tag == tag && report.Path == pages.Path(file)) return report;
        } while (elapsed.Elapsed < TimeSpan.FromSeconds(15));
        throw new TimeoutException("The owned WK document did not answer an authenticated navigation probe.");
    }

    private static async Task Settled(DesktopWebView view, string path) => await Until(async () =>
    {
        WebViewSnapshot snapshot = await view.GetSnapshotAsync();
        return !snapshot.Loading && snapshot.Source?.AbsolutePath == path;
    }, "The native WK document did not settle at its surviving source.");

    private static async Task Until(Func<ValueTask<bool>> condition, string failure)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(10)) { if (await condition()) return; await Task.Delay(20); }
        throw new TimeoutException(failure);
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed record Report(string Tag, string Path, string Nonce, string Epoch, string Capability);
    private sealed class HeldRequest
    {
        internal readonly TaskCompletionSource Started = Signal(), Release = Signal(), Returned = Signal();
        internal CancellationToken Cancellation;
        internal async Task Hold(CancellationToken token)
        {
            Cancellation = token;
            Started.TrySetResult();
            await Release.Task; // Deliberately ignores cancellation; native ownership must retire it.
            Returned.TrySetResult();
        }
    }
    private sealed class Pages(string name)
    {
        internal string Name => name;
        internal readonly HeldRequest Failure = new(), Late = new(), Stopped = new();
        internal readonly Channel<Report> Reports = Channel.CreateBounded<Report>(64);
        internal string Path(string file) => "/" + name + "/" + file;
        internal WebViewOptions Options(string file = "first.html") => new()
        {
            Context = new BrowserContextOptions { Ephemeral = true }, LocalPath = Path(file)[1..], ResourceHandler = Resource
        };
        private async ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken token)
        {
            string path = request.Uri.AbsolutePath;
            if (path == "/netwiv-desktop.js") return new(200, "text/javascript", MacIpcAssets.Sdk);
            if (MacIpcAssets.Modules.TryGetValue(path, out byte[]? module)) return new(200, "text/javascript", module);
            if (path == Path("fail.html"))
            {
                await Failure.Hold(token);
                throw new IOException("Synthetic owned custom resource failure.");
            }
            if (path == Path("stop.html")) await Stopped.Hold(token);
            else if (path == Path("late.html")) await Late.Hold(token);
            else if (path != Path("first.html") && path != Path("second.html")) return new(404, "text/plain", ReadOnlyMemory<byte>.Empty);
            return new(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page), [new("Cache-Control", "no-store")]);
        }
    }
    private const string Page = """
        <!doctype html><meta charset=utf-8><title>Owned WK navigation</title><script type=module>
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        let probing=false;
        window.navigationProbe=async tag=>{
          if(probing)return;probing=true;
          let client;try{
            client=await connectDesktopClient();
            const stringify=JSON.stringify;let capability;
            JSON.stringify=function(value,...options){
              const json=Reflect.apply(stringify,JSON,[value,...options]);
              if(value?.endpoint==='navigation-authority'&&typeof value.capability==='string')capability=value.capability;
              return json;
            };
            try{if(await client.invoke(defineEndpoint('navigation-authority'),tag)!==tag)throw Error('authority echo');}
            finally{JSON.stringify=stringify;}
            if(!capability)throw Error('missing stamped authority');
            await client.invoke(defineEndpoint('navigation-probe'),tag+'|'+location.pathname+'|'+__NETWIV_DOCUMENT_NONCE__+'|'+__NETWIV_DESKTOP__.epoch+'|'+capability);
          }catch{}finally{client?.dispose();probing=false;}
        };
        </script>
        """;
}
