using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args is ["--development-assets"]) return DevelopmentAssetChecks.Run(new WindowsDesktopBackend());
            if (args is ["--script-evaluation"]) return ScriptEvaluationSmoke.Run(new WindowsDesktopBackend());
            if (args is ["--browser-file"]) { RunBrowserFileScenario(); return 0; }
            if (args is ["--ack-stop"]) { RunAcknowledgementStopRace(); return 0; }
            if (args is ["--ipc"]) { RunScenario(); Console.WriteLine("PASS Windows desktop IPC and binary bodies"); return 0; }
            if (args is ["--typed-events"]) { RunEventScenario(); Console.WriteLine("PASS typed, scoped and revoked events"); return 0; }
            if (args.Length == 1 && args[0] == "--window-state-persistence") { RunWindowStatePersistence(); Console.WriteLine("PASS: published native window-state persistence across processes"); return 0; }
            if (args.Length == 4 && args[0] == "--window-state-phase") { RunWindowStatePhase(args[1], args[2], args[3]); return 0; }
            if (args.Length == 1 && args[0] == "--restart-check") { RunRestartCheck(); Console.WriteLine("PASS: published native application restart"); return 0; }
            if (args.Length == 1 && args[0] == "--history-zoom") { RunHistoryZoomScenario(); Console.WriteLine("PASS: native WebView history and zoom"); return 0; }
            if (args.Length == 1 && args[0] == "--engine-options") { RunEngineOptionsScenario(); Console.WriteLine("PASS: native proxy, language, browser arguments and user agent"); return 0; }
            if (args is ["--edit-menu"]) { EditMenuSmoke.Run(); return 0; }
            if (args.Length == 1 && args[0] == "--browser-policy") { RunBrowserPolicyScenario(); Console.WriteLine("PASS: native autofill/profile and per-view zoom settings, reservation races, rollback and revoked creation; visible autofill and keyboard interaction remain unverified"); return 0; }
            if (args.Length == 1 && args[0] == "--shared-profile") { RunSharedProfileScenario(); RunStopDuringCreation(); RunStopDuringCreation(ExternalDropMode.NativeFiles); Console.WriteLine("PASS: native shared-profile close, external-peer lifetime and stopped creation cleanup"); return 0; }
            if (args.Length == 1 && args[0] == "--devtools-policy") { RunDevToolsPolicyScenario(); Console.WriteLine("PASS: native Windows per-view developer-tools permission and unsupported state/close boundaries"); return 0; }
            if (args.Length == 1 && args[0] == "--native-cursors") { RunCursorScenario(); Console.WriteLine("PASS: native grab cursors, raster DPI and ownership"); return 0; }
            if (args.Length == 1 && args[0] == "--cursor-interaction") { RunCursorInteractionScenario(); Console.WriteLine("PASS: actual composition cursor interaction, windowed rejection and ownership"); return 0; }
            if (args.Length == 1 && args[0] == "--hosting-policy") { RunHostingPolicyScenario(); Console.WriteLine("PASS: Windows hosting policy and composition Browser interaction"); return 0; }
            if (args.Length >= 4 && args[0] is "--restart-host" or "--restart-child") { RunRestartProcess(args); return 0; }
            if (args.Length >= 3 && args[0] == "--activation-forward") return ForwardActivation(args);
            if (args.Length == 2 && args[0] == "--profile-peer") { RunProfilePeer(args[1]); return 0; }
            if (args.Length == 1 && args[0] == "--native-files") { RunNativeFileScenario(); Console.WriteLine("PASS: native file dragging"); return 0; }
            if (args.Length == 1 && args[0] == "--focus-policy") { RunFocusPolicyScenario(); RunUnsupportedFocusPolicyScenario(); Console.WriteLine("PASS: Windows focus policy"); return 0; }
            if (args.Length == 1 && args[0] == "--composition-os-pointers") { RunNativeFileScenario(true); Console.WriteLine("PASS: OS pointer ingress"); return 0; }
            RunScenario();
            RunExpandedScenario();
            RunInputScenario();
            RunFocusPolicyScenario();
            RunUnsupportedFocusPolicyScenario();
            RunNativeFileScenario();
            RunActivationScenario();
            RunEventScenario();
            RunSharedProfileScenario();
            RunCreationScenario();
            RunAcknowledgementStopRace();
            RunStopDuringCreation();
            RunStopDuringCreation(ExternalDropMode.NativeFiles);
            Console.WriteLine("PASS: Windows desktop IPC, streams, windows, input, events, activation, resources and cleanup");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL: " + error.GetType().Name + ": " + error.Message);
            Console.Error.WriteLine(new System.Diagnostics.StackTrace(error, false));
            for (Exception? inner = error.InnerException; inner is not null; inner = inner.InnerException)
                Console.Error.WriteLine(inner.GetType().Name + ": " + inner.Message);
            return 1;
        }
    }

    private static void RunScenario()
    {
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        DuplexChecks.Register(builder, SmokeJson.Default.String);
        var stalled = new LargeResourceStream(hold: true);
        var firstReady = Signal();
        var secondReady = Signal();
        var secondDone = Signal();
        var slowStarted = Signal();
        var releaseSlow = Signal();
        var slowFinished = Signal();
        var resourceStarted = Signal();
        var resourceCancelled = Signal();
        var uploadRead = Signal();
        var creditFull = Signal();
        var uploadCancelled = Signal();
        var streamCancelled = Signal();
        var binaryCancelled = Signal();
        int bufferedItems = 0;
        int echoCount = 0;
        int deniedCount = 0;
        int frameCount = 0;
        Exception? guestFailure = null;
        builder.Endpoints.Add("echo", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
        {
            if (context.WindowId != "main" || context.Origin.Host != "netwiv.localhost") throw new InvalidOperationException("Native sender identity was lost.");
            Interlocked.Increment(ref echoCount);
            return ValueTask.FromResult("echo:" + value);
        });
        builder.Endpoints.Add("large.echo", SmokeJson.Default.String, SmokeJson.Default.String,
            (value, _, _) => ValueTask.FromResult(value));
        builder.Endpoints.SetJsonLimits("large.echo", 1048578, 1048578);
        builder.Permissions.AllowLocal("large.echo");
        builder.Endpoints.Add("denied", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { Interlocked.Increment(ref deniedCount); return ValueTask.FromResult(value); });
        builder.Endpoints.Add("policy-denied", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { Interlocked.Increment(ref deniedCount); return ValueTask.FromResult(value); });
        builder.Permissions.RequireRequestPolicy((request, _) =>
        {
            if (request.Context.WindowId != "main" || request.Context.Origin.Host != "netwiv.localhost") throw new InvalidOperationException("Unattested policy sender.");
            if (request.Endpoint == "policy-denied") return ValueTask.FromResult<JsonElement?>(null);
            if (request.Endpoint == "outbound-items" && request.Arguments.GetString() == "denied") return ValueTask.FromResult<JsonElement?>(null);
            if (request.Endpoint == "echo") return ValueTask.FromResult<JsonElement?>(JsonSerializer.SerializeToElement("sanitized", SmokeJson.Default.String));
            return ValueTask.FromResult<JsonElement?>(request.Arguments);
        });
        builder.Endpoints.Add("frame", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { Interlocked.Increment(ref frameCount); return ValueTask.FromResult(value); });
        builder.Endpoints.Add("slow", SmokeJson.Default.String, SmokeJson.Default.String, async (_, _, _) =>
        {
            slowStarted.TrySetResult();
            await releaseSlow.Task.ConfigureAwait(false); // Deliberately complete after document invalidation.
            slowFinished.TrySetResult();
            return "old-document-secret";
        });
        builder.Endpoints.AddBody("body", SmokeJson.Default.String, (bytes, _, _) =>
            ValueTask.FromResult(Convert.ToHexString(bytes.Span)));
        builder.Permissions.AllowLocal("body");
        builder.Endpoints.AddUpload("upload", SmokeJson.Default.String, SmokeJson.Default.String, async (mode, body, context, cancellation) =>
        {
            if (context.WindowId != "main") throw new InvalidOperationException("Upload lost native sender identity.");
            long count = 0;
            var buffer = new byte[8192];
            try
            {
                int read;
                while ((read = await body.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
                {
                    if (mode == "cancel") uploadRead.TrySetResult();
                    if (mode == "bytes") for (int index = 0; index < read; index++)
                        if (buffer[index] != (byte)((count + index) % 251)) throw new InvalidOperationException("Upload bytes changed.");
                    count += read;
                }
                return count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (OperationCanceledException) when (mode == "cancel") { uploadCancelled.TrySetResult(); throw; }
        });
        builder.Endpoints.AddStream("outbound-items", SmokeJson.Default.String, SmokeJson.Default.String,
            (mode, _, cancellation) => Items(mode, cancellation));
        async IAsyncEnumerable<string> Items(string mode, [EnumeratorCancellation] CancellationToken cancellation)
        {
            try
            {
                for (int index = 0; index < 64; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (mode == "cancel" && Interlocked.Increment(ref bufferedItems) == 2) creditFull.TrySetResult();
                    yield return index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    await Task.Yield();
                }
            }
            finally { if (mode == "cancel") streamCancelled.TrySetResult(); }
        }
        builder.Endpoints.Add("stream-count", SmokeJson.Default.String, SmokeJson.Default.String,
            async (_, _, token) =>
            {
                await creditFull.Task.WaitAsync(token);
                return Volatile.Read(ref bufferedItems).ToString(System.Globalization.CultureInfo.InvariantCulture);
            });
        builder.Endpoints.AddBinary("outbound-bytes", SmokeJson.Default.String, (mode, _, _) =>
        {
            byte[] bytes = mode == "empty" ? [] : new byte[mode == "legacy" ? 3 : 1024 * 1024 + 137];
            for (int index = 0; index < bytes.Length; index++) bytes[index] = (byte)(index % 251);
            return ValueTask.FromResult<Stream>(new SmokeReadStream(bytes, () => { if (mode == "cancel") binaryCancelled.TrySetResult(); }));
        });
        builder.Endpoints.Add("report", SmokeJson.Default.String, SmokeJson.Default.String, async (value, _, token) =>
        {
            switch (value)
            {
                case "upload-read": await uploadRead.Task.WaitAsync(token); break;
                case "first": firstReady.TrySetResult(); break;
                case "second": secondReady.TrySetResult(); await slowFinished.Task.WaitAsync(token); break;
                case "done": secondDone.TrySetResult(); break;
                default: guestFailure = new InvalidOperationException("Guest assertion: " + value); secondDone.TrySetResult(); break;
            }
            return value;
        });
        foreach (string endpoint in new[] { "echo", "policy-denied", "upload", "outbound-items", "outbound-bytes", "stream-count", "frame", "slow", "report" }) builder.Permissions.AllowLocal(endpoint);
        using DesktopApplication app = builder.Build();
        app.Run(async session =>
        {
            try
            {
                DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "main", Title = "NetWiv Windows smoke", Width = 640, Height = 480 }, new WebViewOptions
                {
                    ResourceHandler = async (request, cancellation) =>
                    {
                        await Task.Yield();
                        cancellation.ThrowIfCancellationRequested();
                        if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? script)) return new ResourceResponse(200, "text/javascript", script);
                        if (request.Uri.AbsolutePath == "/stalled")
                            return ResourceResponse.FromStream(200, "application/octet-stream", stalled, LargeResourceStream.Size);
                        if (request.Uri.AbsolutePath == "/large")
                            return ResourceResponse.FromStream(200, "application/octet-stream", new LargeResourceStream(), LargeResourceStream.Size);
                        if (request.Uri.AbsolutePath == "/head.txt") return new ResourceResponse(200, "text/plain", request.Method == "HEAD" ? ReadOnlyMemory<byte>.Empty : Encoding.UTF8.GetBytes("head representation")) { HeadRepresentationLength = 19 };
                        if (request.Uri.AbsolutePath == "/missing") return new ResourceResponse(404, "text/plain", ReadOnlyMemory<byte>.Empty);
                        string html = request.Uri.AbsolutePath == "/second.html" ? SecondPage : FirstPage;
                        return new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));
                    }
                });
                await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await uploadCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await streamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await binaryCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await VerifyWindowFeaturesAsync(window);
                // This continuation and Task.Run exercise dispatch from worker threads.
                await Task.Run(async () => { await window.SetTitleAsync("NetWiv worker dispatch"); await window.SetBoundsAsync(680, 500); });
                await window.WebView.EvaluateAsync("void fetch('/stalled').then(r=>r.arrayBuffer()).catch(()=>{});");
                await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await window.NavigateAsync(new Uri(session.LocalAssetBase, "second.html"));
                await Task.WhenAll(stalled.Cancelled.Task, stalled.Closed.Task).WaitAsync(TimeSpan.FromSeconds(10));
                await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
                releaseSlow.TrySetResult();
                await slowFinished.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (guestFailure is not null) throw guestFailure;
                if (echoCount != 1 || deniedCount != 0 || frameCount != 0) throw new InvalidOperationException("IPC authority assertion failed.");
                DesktopWindow pending = await session.CreateWindowAsync(new WindowOptions { Id = "pending", Visible = false }, new WebViewOptions
                {
                    ResourceHandler = async (_, cancellation) =>
                    {
                        resourceStarted.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation).ConfigureAwait(false); }
                        catch (OperationCanceledException) { resourceCancelled.TrySetResult(); throw; }
                        return new ResourceResponse(200, "text/html", ReadOnlyMemory<byte>.Empty);
                    }
                });
                await resourceStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await pending.CloseAsync();
                await resourceCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var closeRequested = Signal();
                EventHandler<WindowClosingEventArgs> veto = (_, args) => { args.Cancel = true; closeRequested.TrySetResult(); };
                window.Closing += veto;
                if (!SmokeNative.PostMessage(((INativeWindowHandle)window.Host).Handle, 0x0010, 0, 0)) throw new InvalidOperationException("Could not request native close.");
                await closeRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await window.SetTitleAsync("Native close veto passed");
                window.Closing -= veto;
                await window.CloseAsync();
                await window.CloseAsync();
            }
            finally { releaseSlow.TrySetResult(); await session.StopAsync(); }
        });
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void RunStopDuringCreation(ExternalDropMode mode = ExternalDropMode.Browser)
    {
        var backend = new WindowsDesktopBackend();
        using DesktopApplication app = DesktopApplication.CreateBuilder(backend).Build();
        bool stoppedDuringCreate = false;
        app.Run(async session =>
        {
            Task<DesktopWindow> creation = session.CreateWindowAsync(new WindowOptions { Id = "creating", Visible = false },
                new WebViewOptions { ExternalDrop = mode }).AsTask();
            // The first queued turn admits creation; this barrier lets its async native
            // environment creation start before requesting shutdown on a later turn.
            await session.Dispatcher.InvokeAsync(() => true);
            backend.RequestStop();
            try { await creation; }
            catch (ObjectDisposedException) { stoppedDuringCreate = true; }
            catch (InvalidOperationException) when (session.State != DesktopSessionState.Running) { stoppedDuringCreate = true; }
        });
        if (!stoppedDuringCreate) throw new InvalidOperationException("Creation was published after shutdown admission closed.");
    }

    private static readonly IReadOnlyDictionary<string, byte[]> FrontendAssets = ReadFrontendAssets();
    private static IReadOnlyDictionary<string, byte[]> ReadFrontendAssets()
    {
        static byte[] Read(string name)
        {
            using Stream source = typeof(Program).Assembly.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            return buffer.ToArray();
        }
        var assets = new Dictionary<string, byte[]> { ["/netwiv-desktop.js"] = Read("NetWiv.FrontendSdk") };
        const string prefix = "NetWiv.Frontend.";
        foreach (string name in typeof(Program).Assembly.GetManifestResourceNames())
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".js", StringComparison.Ordinal))
                assets.Add("/netwiv-desktop/" + name[prefix.Length..], Read(name));
        return assets;
    }

    private const string Helpers = """
        const wait = async () => { while (!globalThis.__NETWIV_DESKTOP__) await new Promise(r => setTimeout(r, 10)); return globalThis.__NETWIV_DESKTOP__; };
        const invoke = (bridge, id, endpoint, args) => new Promise((resolve, reject) => {
          const unsub = bridge.subscribe(m => { if(m.id !== id) return; unsub(); m.ok ? resolve(m.value) : reject(m.error.code); });
          bridge.postMessage(JSON.stringify({type:'invoke',version:1,id,endpoint,args}));
        });
        """;

    private static readonly string FirstPage = "<!doctype html><title>First</title><h1>Windows IPC smoke</h1><script type=module>import {connectDesktopClient,defineEndpoint,defineUploadEndpoint,defineStreamEndpoint,defineBinaryEndpoint} from '/netwiv-desktop.js';" + DuplexChecks.Script + Helpers + """
        (async () => {
          const b = await wait();
          try {
            const client = await connectDesktopClient();
            if (await client.invoke(defineEndpoint('echo'),'value') !== 'echo:sanitized') throw 'host argument sanitization';
            const large = 'x'.repeat(1048576);
            if (await client.invoke(defineEndpoint('large.echo'), large) !== large) throw 'large round trip';
            try { await client.invoke(defineEndpoint('large.echo'), large + 'x'); throw 'missing input limit'; }
            catch(e) { if(e.code !== 'message_too_large') throw e; }
            try { await client.invoke(defineEndpoint('denied'),'value'); throw 'denial'; } catch(e) { if(e.code !== 'permission_denied') throw e; }
            try { await client.invoke(defineEndpoint('policy-denied'),'value'); throw 'host policy denial'; } catch(e) { if(e.code !== 'permission_denied') throw e; }
            const bytes=Uint8Array.from({length:200003},(_,index)=>index%251);
            const body=defineUploadEndpoint('body');
            if(await client.upload(body,{},bytes.subarray(1,4))!=='010203') throw 'typed array slice';
            if(await client.upload(body,{},bytes.buffer.slice(4,7))!=='040506') throw 'array buffer';
            const upload=defineUploadEndpoint('upload');
            if(await client.upload(upload,'bytes',[bytes.subarray(0,100003),bytes.subarray(100003)])!=='200003') throw 'upload bytes';
            if(await client.upload(upload,'empty',[])!=='0') throw 'empty upload';
            const abort=new AbortController();
            async function* cancelledSource(){yield new Uint8Array([1]); await client.invoke(defineEndpoint('report'),'upload-read'); abort.abort(); yield new Uint8Array([2]);}
            try { await client.upload(upload,'cancel',cancelledSource(),{signal:abort.signal}); throw 'upload cancellation'; } catch(error) { if(error.code!=='cancelled') throw error; }
            await duplexChecks(client);
            const items=defineStreamEndpoint('outbound-items');
            let itemCount=0;
            for await(const item of client.stream(items,'full',{bufferSize:2})){if(item!==String(itemCount++))throw 'stream order';}
            if(itemCount!==64)throw 'stream total';
            try{await client.stream(items,'denied').next();throw 'stream policy denial';}catch(error){if(error.code!=='permission_denied')throw error;}
            const bounded=client.stream(items,'cancel',{bufferSize:2});
            const produced=Number(await client.invoke(defineEndpoint('stream-count'),''));
            if(produced!==2)throw 'unbounded stream producer';
            await bounded.return();
            // A pre-existing frontend omits the binaryBytes capability.
            await new Promise((resolve,reject)=>{
              const id='legacy"\\한글';
              let received=false;
              const unsubscribe=b.subscribe(m=>{
                if(m.id!==id)return;
                if(m.type==='stream-item')received=m.encoding==='base64'&&m.data==='AAEC';
                else if(m.type==='stream-end'){
                  unsubscribe();
                  if(m.ok&&received)resolve();else reject('legacy base64 stream');
                }
              });
              b.postMessage(JSON.stringify({type:'stream',version:1,id,endpoint:'outbound-bytes',args:'legacy',credits:2}));
            });
            const binary=defineBinaryEndpoint('outbound-bytes');
            const roundTrips=Promise.all(Array.from({length:8},async (_,i)=>{
              const text='🍓한글\\\u0000'.repeat(i===0?15200:2048)+i;
              if(await client.invoke(defineEndpoint('large.echo'),text)!==text)throw 'concurrent shared JSON replies';
            }));
            let total=0,chunks=0,firstChunk,transport;
            const unsubscribe=b.subscribe(m=>{if(m.type==='stream-item'&&m.encoding)transport=m.encoding;});
            for await(const chunk of client.binary(binary,'full',{bufferSize:2})){
              if(!(chunk instanceof Uint8Array)||chunk.length>49152)throw 'binary chunk bound';
              for(let index=0;index<chunk.length;index++)if(chunk[index]!==((total+index)%251))throw 'binary bytes';
              firstChunk??=chunk;
              total+=chunk.length;chunks++;
            }
            unsubscribe();
            await roundTrips;
            if(total!==1048713||chunks<2)throw 'binary total';
            if(typeof globalThis.__NETWIV_TAKE_REPLY__==='function'&&transport!=='bytes')throw 'shared transport not used';
            if(firstChunk.some((value,i)=>value!==i%251))throw 'retained chunk was overwritten';
            for await(const chunk of client.binary(binary,'empty'))throw 'empty binary';
            const cancelledBinary=client.binary(binary,'cancel',{bufferSize:2});
            await cancelledBinary.next();await cancelledBinary.return();
            const big=await fetch('/large');
            const payload=new Uint8Array(await big.arrayBuffer());
            if(big.status!==200||payload.length!==17*1024*1024+17||payload.some((v,i)=>v!==i%251))throw Error('large resource mismatch');
            if((await fetch('/missing')).status !== 404) throw 'missing resource';
            const get = await fetch('/head.txt'), head = await fetch('/head.txt',{method:'HEAD'});
            if(get.headers.get('content-length') !== head.headers.get('content-length') || (await head.text()) !== '') throw 'HEAD representation length';
            // Capture one valid envelope and replay from an isolated subframe. Only native main-frame ingress may accept it.
            const nativePost = chrome.webview.postMessage.bind(chrome.webview);
            let captured;
            chrome.webview.postMessage = m => { captured=m; };
            b.postMessage(JSON.stringify({type:'invoke',version:1,id:'frame',endpoint:'frame',args:'forged'}));
            chrome.webview.postMessage = nativePost;
            const frame = document.createElement('iframe');
            frame.sandbox='allow-scripts';
            frame.srcdoc='<script>chrome.webview.postMessage('+JSON.stringify(captured)+');<\/script>';
            document.body.append(frame);
            b.postMessage(JSON.stringify({type:'invoke',version:1,id:'old',endpoint:'slow',args:''}));
            await invoke(b,'report','report','first');
          } catch(e) { await invoke(b,'failure','report',String(e)); }
        })();
        </script>
        """;

    private static readonly string SecondPage = "<!doctype html><title>Second</title><h1>Navigation epoch smoke</h1><script type=module>import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';" + Helpers + """
        (async () => {
          const b = await wait();
          const client = await connectDesktopClient();
          let stale=false;
          b.subscribe(m=>{if(m.id==='old') stale=true;});
          const secret='fresh-document'.repeat(4096);
          if(await client.invoke(defineEndpoint('large.echo'),secret)!==secret)throw 'new buffer after navigation';
          await client.invoke(defineEndpoint('report'),'second');
          await client.invoke(defineEndpoint('large.echo'),'drain');
          await client.invoke(defineEndpoint('report'),stale?'stale document result':'done');
        })();
        </script>
        """;
}

internal sealed class SmokeReadStream(byte[] bytes, Action closed) : MemoryStream(bytes, writable: false)
{
    protected override void Dispose(bool disposing) { try { base.Dispose(disposing); } finally { if (disposing) closed(); } }
}

[JsonSerializable(typeof(string))]
internal partial class SmokeJson : JsonSerializerContext;

internal static partial class SmokeNative
{
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    internal static partial nint GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll")]
    internal static partial nint GetWindow(nint window, uint command);
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
