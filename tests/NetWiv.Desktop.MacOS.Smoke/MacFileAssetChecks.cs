using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.MacOS;

internal static class MacFileAssetChecks
{
    internal static int Run()
    {
        var directory = Directory.CreateTempSubdirectory("netwiv-owned-file-assets-").FullName;
        try
        {
            var dataPath = Path.Combine(directory, "selected.bin");
            var largePath = Path.Combine(directory, "large.bin");
            var htmlPath = Path.Combine(directory, "selected.html");
            var svgPath = Path.Combine(directory, "selected.svg");
            var emptyPath = Path.Combine(directory, "empty.bin");
            var forbiddenPath = Path.Combine(directory, "unselected.bin");
            File.WriteAllBytes(dataPath, Enumerable.Range(0, 16).Select(value => (byte)value).ToArray());
            File.WriteAllBytes(largePath, Enumerable.Range(0, 512).Select(value => (byte)value).ToArray());
            File.WriteAllBytes(forbiddenPath, [222, 173, 190, 239]);
            File.WriteAllText(htmlPath, SelectedHtml);
            File.WriteAllText(svgPath, SelectedSvg);
            File.WriteAllBytes(emptyPath, []);
            var backend = new MacOSDesktopBackend();
            var builder = DesktopApplication.CreateBuilder(backend);
            builder.ExitOnLastWindowClose = false;
            var reports = Channel.CreateBounded<(string View, string Value)>(32);
            var nativeHosts = new List<MacOSWindowHost>();
            builder.Endpoints.Add("file-report", MacIpcJson.Default.String, MacIpcJson.Default.String, (value, context, _) =>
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
            Require(nativeHosts.All(host => !host.HasCallbackRoot && host.PendingResourceCount == 0), "File assets retained native owners after stop.");
            Console.WriteLine("PASS: actual WK main/child file capabilities, Range/HEAD/status, open-handle path swap, revoke/budgets and navigation cancellation");
            return 0;

            async Task CheckAsync(DesktopSession session)
            {
                using var main = new FilePage(session.LocalAssetBase, maximumOpenFiles: 5);
                using var child = new FilePage(session.LocalAssetBase, maximumOpenFiles: 1);
                try
                {
                    var window = await session.CreateWindowAsync(new() { Id = "file-assets", InitiallyFocused = false, Visible = false }, main.Options);
                    nativeHosts.Add((MacOSWindowHost)window.Host);
                    await Report(window.WebView, "ready");
                    var view = await window.CreateWebViewAsync("file-child", child.Options, new(0, 0, 240, 180));
                    await Report(view, "ready");
                    using var selected = main.Files.Grant(dataPath, window.WebView.DocumentLifetime);
                    using var large = main.Files.Grant(largePath, window.WebView.DocumentLifetime);
                    using var html = main.Files.Grant(htmlPath, window.WebView.DocumentLifetime);
                    using var svg = main.Files.Grant(svgPath, window.WebView.DocumentLifetime);
                    using var empty = main.Files.Grant(emptyPath, window.WebView.DocumentLifetime);
                    using var childSelected = child.Files.Grant(dataPath, view.DocumentLifetime);
                    foreach (var grant in new[] { selected, large, html, svg, empty, childSelected })
                        Require(!grant.Uri.AbsoluteUri.Contains(directory, StringComparison.Ordinal) && !grant.Uri.AbsoluteUri.Contains("selected", StringComparison.Ordinal),
                            "A file capability exposed its filesystem path.");
                    foreach (var (files, lifetime) in new[] { (main.Files, window.WebView.DocumentLifetime), (child.Files, view.DocumentLifetime) })
                    {
                        try { using var rejected = files.Grant(forbiddenPath, lifetime); throw new InvalidOperationException("The open file budget was ignored."); }
                        catch (InvalidOperationException error) when (error.Message == "The file capability budget is exhausted.") { }
                    }

                    await Execute(window.WebView, "ranges", selected.Uri, childSelected.Uri, large.Uri, html.Uri, svg.Uri, empty.Uri);
                    Require(await main.ForeignStatus.Task.WaitAsync(TimeSpan.FromSeconds(10)) == 403,
                        "A foreign-origin native file request was not denied before reading the selected file.");
                    await Execute(view, "own", childSelected.Uri, selected.Uri);
                    Require(await child.ForeignStatus.Task.WaitAsync(TimeSpan.FromSeconds(10)) == 403,
                        "A foreign-origin child file request was not denied before reading the selected file.");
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
                    await Execute(window.WebView, "gone", large.Uri, html.Uri, svg.Uri, empty.Uri);
                    await Execute(view, "original", childSelected.Uri);

                    childSelected.Dispose();
                    await Execute(view, "gone", childSelected.Uri);
                    await view.CloseAsync();
                    Require(view.IsClosed, "The child file view remained open after close.");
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
        internal WebViewOptions Options => new() { Context = new BrowserContextOptions { Ephemeral = true }, LocalPath = "file-fixture.html", ResourceHandler = Resource };
        private async ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken cancellation)
        {
            if (request.Uri.AbsolutePath == "/stream-echo")
            {
                var body = request.BodyStream ?? throw new InvalidOperationException("The large request was not streamed.");
                var file = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                try
                {
                    await body.CopyToAsync(file, 64 * 1024, cancellation);
                    file.Position = 0;
                    return ResourceResponse.FromStream(200, "application/octet-stream", file, file.Length);
                }
                catch { await file.DisposeAsync(); throw; }
            }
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
            if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return new(200, "text/javascript", MacIpcAssets.Sdk);
            if (MacIpcAssets.Modules.TryGetValue(request.Uri.AbsolutePath, out var module)) return new(200, "text/javascript", module);
            if (request.Uri.AbsolutePath is "/file-fixture.html" or "/after.html") return new(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(Page
                .Replace("__SELECTED_HTML__", Quote(SelectedHtml), StringComparison.Ordinal)
                .Replace("__SELECTED_SVG__", Quote(SelectedSvg), StringComparison.Ordinal)),
                [new("Content-Security-Policy", "default-src 'self'; script-src 'self' 'unsafe-inline'; connect-src 'self' netwiv://other; frame-src 'self'")]);
            return new(404, "text/plain", ReadOnlyMemory<byte>.Empty);
        }
        public void Dispose() => Files.Dispose();
    }

    private static string Quote(Uri value) => Quote(value.AbsolutePath);
    private static string Quote(string value) => JsonSerializer.Serialize(value, MacIpcJson.Default.String);
    private static void Require(bool value, string error) { if (!value) throw new InvalidOperationException(error); }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const string SelectedHtml = "<!doctype html><h1>Synthetic selected HTML</h1><script>parent.postMessage('selected-script-ran','*');</script>";
    private const string SelectedSvg = "<svg xmlns='http://www.w3.org/2000/svg'><text>Synthetic selected SVG</text><script>parent.postMessage('selected-script-ran','*');</script></svg>";

    private const string Page = """
        <!doctype html><meta charset=utf-8><body><script type=module>
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        const client=await connectDesktopClient(),report=value=>client.invoke(defineEndpoint('file-report'),value);
        const bytes=(start,count)=>Array.from({length:count},(_,index)=>start+index);
        async function read(url,status,expected,headers={}){
          const response=await fetch(url,{headers}),body=new Uint8Array(await response.arrayBuffer());
          if(response.status!==status||JSON.stringify([...body])!==JSON.stringify(expected))throw Error('file status/bytes '+status+'/'+response.status);
          if(response.headers.get('Content-Length')!==String(body.length))throw Error('file length');
          if(response.headers.get('Content-Type')!==([200,206,416].includes(status)?'application/octet-stream':'text/plain'))throw Error('file MIME');
          return response;
        }
        async function range(url,value,expected,contentRange,status=206){
          const response=await read(url,status,expected,{Range:value});
          if(response.headers.get('Content-Range')!==contentRange)throw Error('file Content-Range');
        }
        async function byteChecks(own,other){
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
            await read(other,404,[]);await read('/_netwiv/files/unselected.bin',404,[]);await read(own+'?path=unselected.bin',404,[]);
            for(const path of ['/_netwiv/files/%2e%2e/unselected.bin','/_netwiv/files/%2Funselected.bin','/_netwiv/files/%00'])await read(path,404,[]);
            let foreignBlocked=false;try{await fetch('netwiv://other'+own);}catch{foreignBlocked=true;}if(!foreignBlocked)throw Error('foreign file response exposed');
            const method=await fetch(own,{method:'POST'});if(method.status!==405||await method.text()!==''||method.headers.get('Content-Type')!=='text/plain')throw Error('file method');
        }
        async function sandbox(url,type,expected){
            // Establish a real successful representation before treating an iframe as a security check.
            const response=await fetch(url),body=await response.text();
            if(response.status!==200||response.headers.get('Content-Type')!==type||body!==expected
              ||response.headers.get('Content-Length')!==String(new TextEncoder().encode(expected).length)
              ||response.headers.get('Content-Security-Policy')!=="sandbox; default-src 'none'")throw Error('selected representation');
            let ran=false;const observe=event=>{if(event.data==='selected-script-ran')ran=true;};addEventListener('message',observe);
            const frame=document.createElement('iframe'),loaded=new Promise(resolve=>frame.onload=resolve);frame.src=url;document.body.append(frame);await loaded;
            let opaque=false;try{opaque=frame.contentDocument===null;}catch{opaque=true;}
            await new Promise(resolve=>{function barrier(e){if(e.source===window&&e.data==='sandbox-drained'){removeEventListener('message',barrier);resolve();}}addEventListener('message',barrier);window.postMessage('sandbox-drained','*');});frame.remove();removeEventListener('message',observe);
            if(!opaque||ran)throw Error('selected document sandbox');
        }
        globalThis.assetFixture={report,async run(operation,urls){
          const [own,other,large,html,svg,empty]=urls;
          if(operation==='ranges'){
            const upload=new Uint8Array(17*1024*1024+17);
            for(let i=0;i<upload.length;i++)upload[i]=i%251;
            const echo=await fetch('/stream-echo',{method:'POST',body:upload});
            const received=new Uint8Array(await echo.arrayBuffer());
            if(echo.status!==200||received.length!==upload.length||received.some((v,i)=>v!==upload[i]))throw Error('large request/response mismatch');
            await byteChecks(own,other);
            await read(large,413,[]);await range(large,'bytes=508-',bytes(252,4),'bytes 508-511/512');
            const largeHead=await fetch(large,{method:'HEAD'});
            if(largeHead.status!==200||await largeHead.text()!==''||largeHead.headers.get('Content-Length')!=='512')throw Error('bounded large HEAD');
            await read(empty,200,[]);await range(empty,'bytes=0-',[],'bytes */0',416);
            const emptyHead=await fetch(empty,{method:'HEAD'});if(emptyHead.status!==200||await emptyHead.text()!==''||emptyHead.headers.get('Content-Length')!=='0')throw Error('empty HEAD');
            await sandbox(html,'text/html; charset=utf-8',__SELECTED_HTML__);
            await sandbox(svg,'image/svg+xml',__SELECTED_SVG__);
          }else if(operation==='own'){
            await byteChecks(own,other);
          }else if(operation==='original')await read(own,200,bytes(0,16));
          else if(operation==='renewed'){await read(own,404,[]);await read(other,200,Array(16).fill(238));}
          else if(operation==='gone'){for(const url of urls){
            await read(url,404,[]);const head=await fetch(url,{method:'HEAD'});
            if(head.status!==404||await head.text()!==''||head.headers.get('Content-Length')!=='0')throw Error('revoked HEAD');
          }}
          else throw Error('unknown file assertion');
          await report(operation);
        }};
        await report('ready');
        </script>
        """;
}
