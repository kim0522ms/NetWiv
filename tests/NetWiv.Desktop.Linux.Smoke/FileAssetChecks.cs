using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.Linux;

internal static class FileAssetChecks
{
    internal static void Run()
    {
        var directory = Directory.CreateTempSubdirectory("netwiv-owned-file-assets-").FullName;
        var dataPath = Path.Combine(directory, "selected.bin");
        var largePath = Path.Combine(directory, "large.bin");
        var htmlPath = Path.Combine(directory, "selected.html");
        var forbiddenPath = Path.Combine(directory, "unselected.bin");
        File.WriteAllBytes(dataPath, Enumerable.Range(0, 16).Select(value => (byte)value).ToArray());
        File.WriteAllBytes(largePath, Enumerable.Range(0, 512).Select(value => (byte)value).ToArray());
        File.WriteAllBytes(forbiddenPath, [222, 173, 190, 239]);
        File.WriteAllText(htmlPath, SelectedHtml);
        try
        {
            var backend = new LinuxDesktopBackend();
            var builder = DesktopApplication.CreateBuilder(backend);
            builder.ExitOnLastWindowClose = false;
            var reports = Channel.CreateBounded<(string View, string Value)>(32);
            builder.Endpoints.Add("file-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
            {
                if (context.WindowId != "file-assets" || context.Origin.Scheme != "netwiv" || context.Origin.Host != "app"
                    || !reports.Writer.TryWrite((context.WebViewId, value)))
                    throw new InvalidOperationException("The file fixture report lost its document ownership.");
                return ValueTask.FromResult(value);
            });
            builder.Permissions.AllowLocal("file-report");
            using var app = builder.Build();
            Task? work = null;
            app.Run(session => { work = CheckAsync(session); return new ValueTask(work); });
            (work ?? throw new InvalidOperationException("The file asset fixture did not start.")).GetAwaiter().GetResult();
            Require(backend.IsNativeStateReleased && LinuxWindow.CallbackRootCount == 0, "File assets retained native owners after stop.");
            Console.WriteLine("PASS: native main/child file capabilities, Range/HEAD/status, open-handle path swap, revoke/budgets and navigation cancellation");

            async Task CheckAsync(DesktopSession session)
            {
                using var main = new FilePage(session.LocalAssetBase, maximumOpenFiles: 3);
                using var child = new FilePage(session.LocalAssetBase, maximumOpenFiles: 1);
                try
                {
                    var requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
                    var display = await session.Dispatcher.InvokeAsync(SmokeNative.DisplayType);
                    Require((requested != "x11" || display == "GdkX11Display") && (requested != "wayland" || display == "GdkWaylandDisplay"),
                        "File assets did not use the requested native display backend.");
                    var window = await session.CreateWindowAsync(new() { Id = "file-assets", Visible = false }, main.Options);
                    await Report(window.WebView, "ready");
                    var view = await window.CreateWebViewAsync("file-child", child.Options, new(0, 0, 240, 180));
                    await Report(view, "ready");
                    using var selected = main.Files.Grant(dataPath, window.WebView.DocumentLifetime);
                    using var large = main.Files.Grant(largePath, window.WebView.DocumentLifetime);
                    using var html = main.Files.Grant(htmlPath, window.WebView.DocumentLifetime);
                    using var childSelected = child.Files.Grant(dataPath, view.DocumentLifetime);
                    foreach (var grant in new[] { selected, large, html, childSelected })
                        Require(!grant.Uri.AbsoluteUri.Contains(directory, StringComparison.Ordinal) && !grant.Uri.AbsoluteUri.Contains("selected", StringComparison.Ordinal),
                            "A file capability exposed its filesystem path.");
                    try { using var rejected = main.Files.Grant(forbiddenPath, window.WebView.DocumentLifetime); throw new InvalidOperationException("The open file budget was ignored."); }
                    catch (InvalidOperationException error) when (error.Message == "The file capability budget is exhausted.") { }

                    await Execute(window.WebView, "ranges", selected.Uri, childSelected.Uri, large.Uri, html.Uri);
                    Require(await main.ForeignStatus.Task.WaitAsync(TimeSpan.FromSeconds(10)) == 403,
                        "A foreign-origin native file request was not denied before reading the selected file.");
                    await Execute(view, "own", childSelected.Uri, selected.Uri);
                    File.Move(dataPath, Path.Combine(directory, "moved.bin"));
                    File.WriteAllBytes(dataPath, Enumerable.Repeat((byte)238, 16).ToArray());
                    await Execute(window.WebView, "original", selected.Uri);
                    await Execute(view, "original", childSelected.Uri);

                    selected.Dispose();
                    using var replacement = main.Files.Grant(dataPath, window.WebView.DocumentLifetime);
                    Require(replacement.Uri != selected.Uri, "A revoked URL was reused for another grant.");
                    await Execute(window.WebView, "renewed", selected.Uri, replacement.Uri);
                    await Execute(view, "original", childSelected.Uri);

                    // Hold this view's actual scheme request before the file reader.
                    // Navigation must cancel the handler and revoke its document grants.
                    await window.WebView.EvaluateAsync("void fetch(" + Quote(replacement.Uri) + ",{headers:{'X-Synthetic-Hold':'1'}}).catch(()=>{});");
                    await main.HeldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await window.WebView.EvaluateAsync("void fetch('/stalled').then(r=>r.arrayBuffer()).catch(()=>{});");
                    await main.Stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await window.NavigateAsync(new Uri(session.LocalAssetBase, "after.html"));
                    await Report(window.WebView, "ready");
                    await main.HeldCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Task.WhenAll(main.Stalled.Cancelled.Task, main.Stalled.Closed.Task).WaitAsync(TimeSpan.FromSeconds(10));
                    main.ReleaseHeld.TrySetResult();
                    await main.HeldReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    using var fresh = main.Files.Grant(dataPath, window.WebView.DocumentLifetime);
                    Require(fresh.Uri != replacement.Uri, "Navigation reused the old document capability.");
                    await Execute(window.WebView, "renewed", replacement.Uri, fresh.Uri);
                    await Execute(window.WebView, "gone", large.Uri, html.Uri);
                    await Execute(view, "original", childSelected.Uri);

                    childSelected.Dispose();
                    await Execute(view, "gone", childSelected.Uri);
                    await view.CloseAsync();
                    main.Files.Dispose();
                    await Execute(window.WebView, "gone", fresh.Uri);
                    await window.CloseAsync();
                    Require(session.Windows.Count == 0, "File asset windows remained registered after close.");
                }
                finally
                {
                    main.ReleaseHeld.TrySetResult(); child.ReleaseHeld.TrySetResult();
                    await session.StopAsync();
                }
            }
            async Task Execute(DesktopWebView view, string operation, params Uri[] urls)
            {
                await view.EvaluateAsync("void this.assetFixture.run(" + Quote(operation) + ",[" + string.Join(",", urls.Select(Quote))
                    + "]).catch(error=>this.assetFixture.report('error:'+String(error)));");
                await Report(view, operation);
            }
            async Task Report(DesktopWebView view, string expected)
            {
                var report = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                Require(report == (view.Id, expected), "Unexpected file asset browser assertion: " + report.Value);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class FilePage(Uri origin, int maximumOpenFiles) : IDisposable
    {
        internal readonly LargeResourceStream Stalled = new(hold: true);
        internal readonly FileAssetRegistry Files = new(origin, maximumOpenFiles, maximumRangeBytes: 4, maximumWholeFileBytes: 256);
        internal readonly TaskCompletionSource HeldStarted = Signal(), HeldCancelled = Signal(), HeldReturned = Signal(), ReleaseHeld = Signal();
        internal readonly TaskCompletionSource<int> ForeignStatus = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal WebViewOptions Options => new() { LocalPath = "file-fixture.html", ResourceHandler = Resource };
        private async ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken cancellation)
        {
            if (request.Uri.AbsolutePath == "/large")
                return ResourceResponse.FromStream(200, "application/octet-stream", new LargeResourceStream(), LargeResourceStream.Size);
            if (request.Uri.AbsolutePath == "/stalled")
                return ResourceResponse.FromStream(200, "application/octet-stream", Stalled, LargeResourceStream.Size);
            if (Files.Handles(request.Uri))
            {
                if (request.Headers.Any(header => header.Key.Equals("X-Synthetic-Hold", StringComparison.OrdinalIgnoreCase)))
                {
                    using var registration = cancellation.Register(() => HeldCancelled.TrySetResult());
                    HeldStarted.TrySetResult();
                    try { await ReleaseHeld.Task; return await Files.HandleAsync(request, cancellation); }
                    finally { HeldReturned.TrySetResult(); }
                }
                var response = await Files.HandleStreamAsync(request, cancellation);
                if (request.Uri.Host != origin.Host) ForeignStatus.TrySetResult(response.Status);
                return response;
            }
            if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return new(200, "text/javascript", Fixtures.Sdk);
            if (Fixtures.Modules.TryGetValue(request.Uri.AbsolutePath, out var module)) return new(200, "text/javascript", module);
            if (request.Uri.AbsolutePath is "/file-fixture.html" or "/after.html") return new(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page.Replace("__SELECTED_HTML__", Quote(SelectedHtml), StringComparison.Ordinal)),
                [new("Content-Security-Policy", "default-src 'self'; script-src 'self' 'unsafe-inline'; connect-src 'self' netwiv://other; frame-src 'self'")]);
            return new(404, "text/plain", ReadOnlyMemory<byte>.Empty);
        }
        public void Dispose() => Files.Dispose();
    }

    private static string Quote(Uri value) => Quote(value.AbsolutePath);
    private static string Quote(string value) => JsonSerializer.Serialize(value, SmokeJson.Default.String);
    private static void Require(bool value, string error) { if (!value) throw new InvalidOperationException(error); }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const string SelectedHtml = "<!doctype html><h1>Synthetic selected HTML</h1><script>parent.postMessage('selected-script-ran','*');</script>";

    private const string Page = """
        <!doctype html><meta charset=utf-8><body><script type=module>
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        const client=await connectDesktopClient(),report=value=>client.invoke(defineEndpoint('file-report'),value);
        const bytes=(start,count)=>Array.from({length:count},(_,index)=>start+index);
        async function read(url,status,expected,headers={}){
          const response=await fetch(url,{headers}),body=new Uint8Array(await response.arrayBuffer());
          if(response.status!==status||JSON.stringify([...body])!==JSON.stringify(expected))throw Error('file status/bytes '+status+'/'+response.status);
          if(response.headers.get('Content-Length')!==String(body.length))throw Error('file length');
          return response;
        }
        async function range(url,value,expected,contentRange,status=206){
          const response=await read(url,status,expected,{Range:value});
          if(response.headers.get('Content-Range')!==contentRange)throw Error('file Content-Range');
        }
        globalThis.assetFixture={report,async run(operation,urls){
          const [own,other,large,html]=urls;
          if(operation==='ranges'){
            const big=await fetch('/large');
            const payload=new Uint8Array(await big.arrayBuffer());
            if(big.status!==200||payload.length!==17*1024*1024+17||payload.some((v,i)=>v!==i%251))throw Error('large resource mismatch');
            const response=await read(own,200,bytes(0,16));
            if(response.headers.get('Content-Type')!=='application/octet-stream'||response.headers.get('Accept-Ranges')!=='bytes'
              ||response.headers.get('Cache-Control')!=='no-store'||response.headers.get('X-Content-Type-Options')!=='nosniff'
              ||response.headers.get('Content-Security-Policy')!=="sandbox; default-src 'none'")throw Error('file security/MIME headers');
            await range(own,'bytes=2-5',bytes(2,4),'bytes 2-5/16');
            await range(own,'bytes=4-',bytes(4,4),'bytes 4-7/16');
            await range(own,'bytes=-3',bytes(13,3),'bytes 13-15/16');
            for(const invalid of ['bytes=16-','bytes=3-2','bytes=abc','bytes=-0'])await range(own,invalid,[],'bytes */16',416);
            await read(own,200,bytes(0,16),{Range:'bytes=0-0,2-2'});
            await read(own,200,bytes(0,16),{Range:'items=0-0'});
            await read(own,200,bytes(0,16),{Range:'bytes=1-2','If-Range':'"unknown"'});
            const head=await fetch(own,{method:'HEAD',headers:{Range:'bytes=1-2'}});
            if(head.status!==200||await head.text()!==''||head.headers.get('Content-Length')!=='16'||head.headers.get('Content-Range')!==null)throw Error('file HEAD');
            await read(large,413,[]);await range(large,'bytes=508-',bytes(252,4),'bytes 508-511/512');
            const largeHead=await fetch(large,{method:'HEAD'});
            if(largeHead.status!==200||await largeHead.text()!==''||largeHead.headers.get('Content-Length')!=='512')throw Error('bounded large HEAD');
            await read(other,404,[]);await read('/_netwiv/files/unselected.bin',404,[]);await read(own+'?path=unselected.bin',404,[]);
            let foreignBlocked=false;try{await fetch('netwiv://other'+own);}catch{foreignBlocked=true;}if(!foreignBlocked)throw Error('foreign file response exposed');
            const method=await fetch(own,{method:'POST'});if(method.status!==405||await method.text()!=='')throw Error('file method');
            const selectedHtml=await fetch(html);
            if(selectedHtml.status!==200||selectedHtml.headers.get('Content-Type')!=='text/html; charset=utf-8'
              ||await selectedHtml.text()!==__SELECTED_HTML__)throw Error('selected HTML representation');
            let ran=false;addEventListener('message',event=>{if(event.data==='selected-script-ran')ran=true;});
            const frame=document.createElement('iframe'),loaded=new Promise(resolve=>frame.onload=resolve);frame.src=html;document.body.append(frame);await loaded;
            let opaque=false;try{opaque=frame.contentDocument===null;}catch{opaque=true;}
            await new Promise(resolve=>{function barrier(e){if(e.source===window&&e.data==='sandbox-drained'){removeEventListener('message',barrier);resolve();}}addEventListener('message',barrier);window.postMessage('sandbox-drained','*');});if(!opaque||ran)throw Error('selected HTML sandbox');frame.remove();
          }else if(operation==='own'){
            await read(own,200,bytes(0,16));await read(other,404,[]);
          }else if(operation==='original')await read(own,200,bytes(0,16));
          else if(operation==='renewed'){await read(own,404,[]);await read(other,200,Array(16).fill(238));}
          else if(operation==='gone'){for(const url of urls)await read(url,404,[]);}
          else throw Error('unknown file assertion');
          await report(operation);
        }};
        await report('ready');
        </script>
        """;
}
