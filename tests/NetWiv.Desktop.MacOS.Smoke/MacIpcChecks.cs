using System.Text;
using System.Threading.Channels;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;
using NetWiv.Desktop.Bindings;
using NetWiv.Desktop.MacOS;

internal static class MacIpcChecks
{
    internal static int Run()
    {
        var backend = new MacOSDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        var bindings = new DesktopGuestBindings(new()
        {
            ApplicationEventSources = ["events-main"],
            WindowAccess = new Dictionary<string, IReadOnlyCollection<string>> { ["events-main"] = ["events-selected"] }
        });
        bindings.Register(builder.Endpoints); builder.Lifecycles.Add(bindings);
        var reports = Channel.CreateBounded<string>(64);
        var nativeHosts = new List<MacOSWindowHost>();
        var transfers = new MacIpcTransfers(builder);
        var cancellation = new MacIpcCancellation(builder);
        builder.Endpoints.Add("event-report", MacIpcJson.Default.String, MacIpcJson.Default.String, (value, _, _) =>
        {
            if (!reports.Writer.TryWrite(value)) throw new InvalidOperationException("Unexpected event report overflow.");
            return ValueTask.FromResult(value);
        });
        builder.Endpoints.Add("json-reply", MacIpcJson.Default.String, MacIpcJson.Default.MacRawReply,
            (json, _, _) => ValueTask.FromResult(new MacRawReply(json)));
        foreach (var endpoint in new[] { "event-report", "json-reply", "desktop.app.info", "desktop.events.listen", "desktop.events.emit" }) builder.Permissions.AllowLocal(endpoint);
        using var app = builder.Build();
        Task? work = null;
        app.Run(session => { work = CheckAsync(session); return new ValueTask(work); });
        (work ?? throw new InvalidOperationException("The event fixture did not start.")).GetAwaiter().GetResult();
        if (nativeHosts.Any(host => host.HasCallbackRoot || host.PendingResourceCount != 0))
            throw new InvalidOperationException("The IPC fixture retained a native callback root or scheme request after shutdown.");
        Console.WriteLine("PASS: actual WK SDK event listen/once/App-window-WebView routes, explicit unlisten and navigation/close disposal");
        return 0;

        async Task CheckAsync(DesktopSession session)
        {
            try
            {
                var main = await session.CreateWindowAsync(new() { InitiallyFocused = false, Id = "events-main", Visible = false }, Options("main"));
                nativeHosts.Add((MacOSWindowHost)main.Host);
                await ReadReports("main:ready");
                var child = await main.CreateWebViewAsync("events-child", Options("child"), new(0, 0, 240, 180));
                await ReadReports("child:ready");
                var selected = await session.CreateWindowAsync(new() { InitiallyFocused = false, Id = "events-selected", Visible = false }, Options("selected"));
                nativeHosts.Add((MacOSWindowHost)selected.Host);
                await ReadReports("selected:ready");
                var foreign = await session.CreateWindowAsync(new() { InitiallyFocused = false, Id = "events-foreign", Visible = false }, Options("foreign"));
                nativeHosts.Add((MacOSWindowHost)foreign.Host);
                await ReadReports("foreign:ready");
                await main.WebView.EvaluateAsync(EmitScript);
                await ReadReports("main:once", "main:helper", "main:unlisten", "main:Window:window", "child:Window:window",
                    "selected:Window:selected", "child:WebView:view", "main:App:app", "child:App:app", "selected:App:app", "main:sent");
                await child.NavigateAsync(new Uri(session.LocalAssetBase, "event-after.html"));
                await ReadReports("child:after");
                await main.WebView.EvaluateAsync(AfterScript);
                await ReadReports("main:Window:after", "main:App:after", "selected:App:after", "main:after-sent");
                await selected.CloseAsync();
                await main.WebView.EvaluateAsync(FinalScript);
                await ReadReports("main:disposed");
                await main.NavigateAsync(new Uri(session.LocalAssetBase, "transfer.html"));
                await ReadReports("transfer:ready");
                await transfers.NavigationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await cancellation.Started("navigation").WaitAsync(TimeSpan.FromSeconds(10));
                await cancellation.Started("late").WaitAsync(TimeSpan.FromSeconds(10));
                await main.NavigateAsync(new Uri(session.LocalAssetBase, "replacement.html"));
                await ReadReports("replacement:ready");
                await transfers.VerifyNavigationAsync();
                await cancellation.VerifyClosed("navigation");
                await cancellation.ReleaseLate();
                await main.WebView.EvaluateAsync("void this.ipcFixture.checkReplacement();");
                await ReadReports("replacement:clean");
                await main.WebView.EvaluateAsync("void this.ipcFixture.startClose();");
                await cancellation.Started("close").WaitAsync(TimeSpan.FromSeconds(10));
                await main.CloseAsync();
                if (!child.IsClosed) throw new InvalidOperationException("The IPC fixture retained a child after its parent closed.");
                await cancellation.VerifyClosed("close");
                cancellation.VerifySecurity();
                await foreign.CloseAsync();
                Console.WriteLine("PASS: actual WK SDK invoke abort, pre-abort, navigation/window-close cancellation and security rejection");
                if (reports.Reader.TryRead(out var unexpected)) throw new InvalidOperationException("Unexpected native event recipient: " + unexpected);
            }
            finally { await session.StopAsync(); }
        }
        async Task ReadReports(params string[] expected)
        {
            var remaining = expected.ToHashSet(StringComparer.Ordinal);
            for (var index = 0; index < expected.Length; index++)
            {
                var actual = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
                if (!remaining.Remove(actual)) throw new InvalidOperationException("Guest event assertion: " + actual);
            }
        }
    }
    private static WebViewOptions Options(string name) => new()
    {
        Context = new BrowserContextOptions { Ephemeral = true },
        LocalPath = name + ".html",
        ResourceHandler = (request, _) =>
        {
            if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", MacIpcAssets.Sdk));
            if (MacIpcAssets.Modules.TryGetValue(request.Uri.AbsolutePath, out var module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
            if (request.Uri.AbsolutePath == "/transfer-checks.js") return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", Encoding.UTF8.GetBytes(MacIpcTransfers.Script)));
            if (request.Uri.AbsolutePath == "/transfer.html") return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(MacIpcCancellation.TransferPage)));
            if (request.Uri.AbsolutePath == "/replacement.html") return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(MacIpcCancellation.ReplacementPage)));
            if (request.Uri.AbsolutePath == "/frame.html") return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(MacIpcCancellation.FramePage)));
            var body = request.Uri.AbsolutePath == "/event-after.html" ? "await report('child:after');" : """
                if(name==='main'||name==='child'){
                  const raw=wire=>client.invoke(defineEndpoint('json-reply'),wire);
                  const literal="\"});this.unexpected=true;//'\\\r\n\0";
                  if(await raw(JSON.stringify(literal))!==literal||actual.unexpected)throw Error('JSON string literal');
                  const text=literal+'한국어\u2028\u2029'+'\\'.repeat(40000);
                  const value=await raw('{"__proto__":false,"\\u005f_proto__":{"marker":17},"text":'+JSON.stringify(text)+'}');
                  if(value.text!==text||!Object.prototype.hasOwnProperty.call(value,'__proto__')||value.__proto__.marker!==17||
                    Object.getPrototypeOf(value)!==Object.prototype||actual.unexpected)throw Error('custom JSON reply');
                }
                const listeners=[];actual.eventFixture={api,client,createDesktopApi,report,listeners};
                for(const scope of ['Window','WebView','App']){
                  const sub=api.events.listen('route',{scope});await sub.ready;listeners.push(sub);
                  void(async()=>{try{for await(const event of sub){
                    const expectedWindow='events-'+(name==='child'?'main':name);
                    if(event.name!=='route'||event.target.kind!==scope
                      ||(scope==='Window'&&event.target.windowId!==expectedWindow)
                      ||(scope==='WebView'&&event.target.webViewId!=='events-child')
                      ||event.payload.text!=='synthetic 한국어'||event.payload.values.join(',')!=='0,255')throw'event fidelity/route';
                    await report(name+':'+scope+':'+event.payload.marker);
                  }}catch(error){await report('FAIL:'+String(error));}})();
                }await report(name+':ready');
                """;
            var html = "<!doctype html><meta charset=utf-8><title>Owned event fixture</title><script type=module>"
                + "import {connectDesktopClient,defineEndpoint,createDesktopApi} from '/netwiv-desktop.js';"
                + "const actual=window,client=await connectDesktopClient(),api=createDesktopApi(client),name='" + name + "';"
                + "const report=value=>client.invoke(defineEndpoint('event-report'),value);try{" + body + "}catch(error){await report('FAIL:'+String(error));}</script>";
            return ValueTask.FromResult(new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html)));
        }
    };
    private const string EmitScript = """
        void(async()=>{const{api,client,createDesktopApi,report}=this.eventFixture;try{
          const once=api.events.listen('one',{scope:'Window',once:true});await once.ready;
          if((await api.events.emit('one',{value:1})).delivered!==1)throw'once initial count';
          if((await api.events.emit('one',{value:2})).delivered!==0)throw'once retired too late';
          const item=await once.next();if(item.done||item.value.payload.value!==1||item.value.target.windowId!=='events-main')throw'once item';
          if(!(await once.next()).done)throw'once remained open';await once.unsubscribe();await report('main:once');
          // once returns the event promise. Observe its own registration before the first emit.
          let registered;
          const ready=new Promise(resolve=>{registered=resolve;});
          const observed=createDesktopApi({async *stream(...args){
            for await(const frame of client.stream(...args)){
              if(frame.kind==='Ready')registered();
              yield frame;
            }
          }});
          const helper=observed.events.once('helper',{scope:'Window'});
          await Promise.race([ready,helper]);
          if((await api.events.emit('helper',{value:'helper'})).delivered!==1||(await helper).payload.value!=='helper')throw'once helper';
          if((await api.events.emit('helper',{})).delivered!==0)throw'helper remained registered';await report('main:helper');
          const retired=api.events.listen('retired',{scope:'Window'});await retired.ready;await retired.unsubscribe();
          if(!(await retired.next()).done)throw'unsubscribe did not close local iteration';
          let removed=false;for(let turn=0;turn<64;turn++){if((await api.events.emit('retired',{})).delivered===0){removed=true;break;}await api.app.info();}
          if(!removed)throw'native unlisten cleanup did not finish';await report('main:unlisten');
          const payload=marker=>({marker,text:'synthetic 한국어',values:[0,255]});
          if((await api.events.emit('route',payload('window'),{kind:'Window'})).delivered!==2)throw'window recipients';
          if((await api.events.emit('route',payload('selected'),{kind:'Window',windowId:'events-selected'})).delivered!==1)throw'selected window recipients';
          if((await api.events.emit('route',payload('view'),{kind:'WebView',webViewId:'events-child'})).delivered!==1)throw'view recipients';
          if((await api.events.emit('route',payload('app'),{kind:'App'})).delivered!==3)throw'app recipient permission';
          let denied=false;try{await api.events.emit('route',{}, {kind:'Window',windowId:'events-foreign'});}catch{denied=true;}
          if(!denied)throw'foreign target accepted';await report('main:sent');
        }catch(error){await report('FAIL:'+String(error));}})();
        """;
    private const string AfterScript = """
        void(async()=>{const{api,report}=this.eventFixture;try{
          const payload={marker:'after',text:'synthetic 한국어',values:[0,255]};
          if((await api.events.emit('route',payload,{kind:'WebView',webViewId:'events-child'})).delivered!==0)throw'revoked document received event';
          if((await api.events.emit('route',payload,{kind:'Window'})).delivered!==1)throw'old child window subscription';
          if((await api.events.emit('route',payload,{kind:'App'})).delivered!==2)throw'old child app subscription';
          await report('main:after-sent');
        }catch(error){await report('FAIL:'+String(error));}})();
        """;
    private const string FinalScript = """
        void(async()=>{const{api,report,listeners}=this.eventFixture;try{
          const once=api.events.listen('closed',{scope:'App'});await once.ready;await once.unsubscribe();
          for(const listener of listeners)await listener.unsubscribe();
          let removed=false;for(let turn=0;turn<64;turn++){
            const windowCount=(await api.events.emit('route',{}, {kind:'Window'})).delivered;
            const appCount=(await api.events.emit('route',{}, {kind:'App'})).delivered;
            if(windowCount===0&&appCount===0){removed=true;break;}await api.app.info();
          }if(!removed)throw'closed document or explicit listeners remained';await report('main:disposed');
        }catch(error){await report('FAIL:'+String(error));}})();
        """;
}

internal sealed class MacIpcCancellation
{
    private readonly Dictionary<string, TaskCompletionSource> started = new(StringComparer.Ordinal), closed = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource releaseLate = Signal(), lateFinished = Signal();
    private int waitCalls, protectedCalls, deniedCalls;

    internal MacIpcCancellation(DesktopApplicationBuilder builder)
    {
        foreach (var mode in new[] { "abort", "navigation", "close", "late" }) { started.Add(mode, Signal()); closed.Add(mode, Signal()); }
        builder.Endpoints.Add("ipc-wait", MacIpcJson.Default.String, MacIpcJson.Default.String, async (mode, _, cancellation) =>
        {
            Interlocked.Increment(ref waitCalls);
            started[mode].TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellation); return "unexpected completion"; }
            finally
            {
                if (!cancellation.IsCancellationRequested) closed[mode].TrySetException(new InvalidOperationException("A native invoke ended without cancellation."));
                else closed[mode].TrySetResult();
            }
        });
        builder.Endpoints.Add("ipc-late", MacIpcJson.Default.String, MacIpcJson.Default.String, async (_, _, cancellation) =>
        {
            started["late"].TrySetResult();
            await releaseLate.Task; // Deliberately ignore cancellation; the old document must never receive its reply.
            if (!cancellation.IsCancellationRequested) throw new InvalidOperationException("Late producer retained its document authority.");
            lateFinished.TrySetResult();
            return "synthetic-stale-secret";
        });
        builder.Endpoints.Add("ipc-protected", MacIpcJson.Default.String, MacIpcJson.Default.String, (value, _, _) =>
        { Interlocked.Increment(ref protectedCalls); return ValueTask.FromResult(value); });
        builder.Endpoints.Add("ipc-denied", MacIpcJson.Default.String, MacIpcJson.Default.String, (value, _, _) =>
        { Interlocked.Increment(ref deniedCalls); return ValueTask.FromResult(value); });
        builder.Endpoints.Add("ipc-check", MacIpcJson.Default.String, MacIpcJson.Default.String, async (mode, _, _) =>
        {
            if (mode == "abort-started") await Started("abort").WaitAsync(TimeSpan.FromSeconds(10));
            else if (mode == "abort-closed") await VerifyClosed("abort");
            else if (mode == "replacement") { await lateFinished.Task.WaitAsync(TimeSpan.FromSeconds(10)); VerifySecurity(expectedWaitCalls: 2); }
            else throw new InvalidOperationException("Unknown cancellation assertion.");
            return "ok";
        });
        foreach (var endpoint in new[] { "ipc-wait", "ipc-late", "ipc-protected", "ipc-denied", "ipc-check" }) builder.Permissions.AllowLocal(endpoint);
        builder.Permissions.DenyLocal("ipc-denied");
    }
    internal Task Started(string mode) => started[mode].Task;
    internal Task VerifyClosed(string mode) => closed[mode].Task.WaitAsync(TimeSpan.FromSeconds(10));
    internal async Task ReleaseLate() { releaseLate.TrySetResult(); await lateFinished.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
    internal void VerifySecurity(int expectedWaitCalls = 3)
    {
        if (Volatile.Read(ref waitCalls) != expectedWaitCalls || Volatile.Read(ref protectedCalls) != 1 || Volatile.Read(ref deniedCalls) != 0)
            throw new InvalidOperationException("Pre-abort, forged frame/capability or denied IPC reached a native endpoint.");
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal const string TransferPage = """
        <!doctype html><meta charset=utf-8><title>Synthetic WK transfers</title><script type=module>
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        import {runMacIpcTransfers} from '/transfer-checks.js';
        const client=await connectDesktopClient(),report=value=>client.invoke(defineEndpoint('event-report'),value);
        const invoke=(name,value,options)=>client.invoke(defineEndpoint(name),value,options);
        try {
          // Capture only this fixture's genuinely stamped main-document envelope.
          // Replaying valid authority from the child's own native handler isolates the native frame check.
          const stringify=JSON.stringify;let stamped;
          JSON.stringify=function(value,...options){
            const json=Reflect.apply(stringify,JSON,[value,...options]);
            if(value?.endpoint==='ipc-protected'&&typeof value.capability==='string')stamped=json;
            return json;
          };
          try{if(await invoke('ipc-protected','synthetic 한국어')!=='synthetic 한국어')throw Error('typed invoke fidelity');}
          finally{JSON.stringify=stringify;}
          if(!stamped)throw Error('main authority replay fixture did not capture its envelope');
          for(const endpoint of ['ipc-denied','ipc-unregistered']){
            try{await invoke(endpoint,'bad');throw Error('endpoint allowed');}catch(error){if(error.code!=='permission_denied')throw error;}
          }
          webkit.messageHandlers.netwiv.postMessage(JSON.stringify({version:1,type:'invoke',id:'forged',endpoint:'ipc-protected',args:'forged',epoch:__NETWIV_DESKTOP__.epoch,capability:'forged'}));
          const frame=document.createElement('iframe');
          const frameDone=new Promise(resolve=>addEventListener('message',event=>{if(event.source===frame.contentWindow)resolve(event.data);}));
          frame.src='netwiv://app/frame.html';document.body.append(frame);if(await frameDone!=='isolated')throw Error('subframe received bridge');
          const replayed=new Promise(resolve=>addEventListener('message',event=>{if(event.source===frame.contentWindow&&event.data==='replayed')resolve();}));
          frame.contentWindow.postMessage({kind:'replay',payload:stamped},'*');await replayed;
          const pre=new AbortController();pre.abort();
          try{await invoke('ipc-wait','pre-aborted',{signal:pre.signal});throw Error('pre-abort accepted');}catch(error){if(error.code!=='cancelled')throw error;}
          const abort=new AbortController(),waiting=invoke('ipc-wait','abort',{signal:abort.signal});
          await invoke('ipc-check','abort-started');abort.abort();
          try{await waiting;throw Error('abort accepted');}catch(error){if(error.code!=='cancelled')throw error;}
          await invoke('ipc-check','abort-closed');
          await runMacIpcTransfers(client);
          void invoke('ipc-wait','navigation').catch(()=>{});
          void invoke('ipc-late','navigation').catch(()=>{});
          await report('transfer:ready');
        }catch(error){await report('FAIL:'+String(error));}
        </script>
        """;
    internal const string ReplacementPage = """
        <!doctype html><meta charset=utf-8><title>Replacement WK document</title><script type=module>
        import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
        const actual=window,client=await connectDesktopClient(),report=value=>client.invoke(defineEndpoint('event-report'),value);
        let stale=false;__NETWIV_DESKTOP__.subscribe(message=>{if(message.value==='synthetic-stale-secret')stale=true;});
        actual.ipcFixture={
          async checkReplacement(){try{
            await client.invoke(defineEndpoint('ipc-check'),'replacement');
            if(stale)throw Error('stale reply entered replacement document');await report('replacement:clean');
          }catch(error){await report('FAIL:'+String(error));}},
          startClose(){void client.invoke(defineEndpoint('ipc-wait'),'close').catch(()=>{});}
        };
        await report('replacement:ready');
        </script>
        """;
    internal const string FramePage = """
        <!doctype html><script>
        if(typeof __NETWIV_DESKTOP__!=='undefined'||typeof __NETWIV_NATIVE_POST__!=='undefined')parent.postMessage('FAIL:frame bridge','*');
        else {
          addEventListener('message',event=>{
            if(event.source!==parent||event.data?.kind!=='replay')return;
            const replay=JSON.parse(event.data.payload);replay.id='subframe-valid-authority';replay.args='subframe replay';
            webkit.messageHandlers.netwiv.postMessage(JSON.stringify(replay));
            replay.id='large-subframe';replay.args='x'.repeat(65536);
            webkit.messageHandlers.netwiv.postMessage(JSON.stringify(replay));
            parent.postMessage('replayed','*');
          });
          parent.postMessage('isolated','*');
        }
        </script>
        """;
}

[JsonConverter(typeof(MacRawReplyConverter))]
internal sealed record MacRawReply(string Json);

internal sealed class MacRawReplyConverter : JsonConverter<MacRawReply>
{
    public override MacRawReply Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw new NotSupportedException();
    public override void Write(Utf8JsonWriter writer, MacRawReply value, JsonSerializerOptions options) => writer.WriteRawValue(value.Json);
}

[JsonSerializable(typeof(MacRawReply))]
[JsonSerializable(typeof(string))]
internal partial class MacIpcJson : JsonSerializerContext;

internal static class MacIpcAssets
{
    internal static readonly byte[] Sdk = ReadSdk();
    internal static readonly IReadOnlyDictionary<string, byte[]> Modules = new Dictionary<string, byte[]>
    {
        ["/netwiv-desktop/index.js"] = ReadSdk(".index.js"), ["/netwiv-desktop/desktop.js"] = ReadSdk(".desktop.js"),
        ["/netwiv-desktop/streams.js"] = ReadSdk(".streams.js"), ["/netwiv-desktop/uploads.js"] = ReadSdk(".uploads.js"),
        ["/netwiv-desktop/extensions.js"] = ReadSdk(".extensions.js")
    };
    private static byte[] ReadSdk(string suffix = "")
    {
        using var source = typeof(MacIpcAssets).Assembly.GetManifestResourceStream("NetWiv.Desktop.SDK" + suffix)
            ?? throw new InvalidOperationException("The embedded owned SDK module is missing.");
        using var target = new MemoryStream(); source.CopyTo(target); return target.ToArray();
    }
}

internal sealed class MacIpcTransfers
{
    private readonly TaskCompletionSource creditFull = NewSignal(), creditClosed = NewSignal(), binaryClosed = NewSignal(), uploadPaused = NewSignal(), uploadClosed = NewSignal(), navigationClosed = NewSignal();
    internal readonly TaskCompletionSource NavigationStarted = NewSignal();
    private int produced, cancelledBinaryRead;
    private CancellationToken navigationToken, uploadToken;
    internal MacIpcTransfers(DesktopApplicationBuilder builder)
    {
        DuplexChecks.Register(builder, MacIpcJson.Default.String);
        builder.Endpoints.AddStream("transfer-items", MacIpcJson.Default.String, MacIpcJson.Default.String, Items);
        builder.Endpoints.AddBinary("transfer-bytes", MacIpcJson.Default.String, (value, _, _) =>
            ValueTask.FromResult<Stream>(new PatternStream(value == "empty" ? 0 : value == "cancel" ? 4 * 1024 * 1024 : 196625,
                value == "cancel" ? count => Interlocked.Add(ref cancelledBinaryRead, count) : null, value == "cancel" ? () => binaryClosed.TrySetResult() : null)));
        builder.Endpoints.AddUpload("transfer-upload", MacIpcJson.Default.String, MacIpcJson.Default.String, async (value, body, _, cancellation) =>
        {
            var buffer = new byte[8192]; var count = 0;
            if (value == "cancel")
            {
                uploadToken = cancellation;
                try
                {
                    if (await body.ReadAsync(buffer.AsMemory(0, 1), cancellation) != 1) throw new InvalidOperationException("The upload did not supply its first byte.");
                    uploadPaused.TrySetResult();
                    await Task.Delay(Timeout.Infinite, cancellation);
                }
                finally { uploadClosed.TrySetResult(); }
            }
            int read;
            while ((read = await body.ReadAsync(buffer, cancellation)) != 0)
            {
                for (var index = 0; index < read; index++) if (buffer[index] != (byte)(count + index)) throw new InvalidOperationException("Uploaded bytes changed.");
                count += read;
            }
            if (count.ToString(CultureInfo.InvariantCulture) != value) throw new InvalidOperationException("The upload length changed.");
            return count.ToString(CultureInfo.InvariantCulture);
        });
        builder.Endpoints.Add("transfer-check", MacIpcJson.Default.String, MacIpcJson.Default.String, async (value, _, _) =>
        {
            switch (value)
            {
                case "paused":
                    await creditFull.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (Volatile.Read(ref produced) != 2) throw new InvalidOperationException("An unconsumed native stream exceeded two credits.");
                    break;
                case "items-closed":
                    await creditClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (Volatile.Read(ref produced) > 3) throw new InvalidOperationException("The producer exceeded two initial credits and one consumed item.");
                    break;
                case "binary-closed":
                    await binaryClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (Volatile.Read(ref cancelledBinaryRead) is <= 0 or > 2 * 48 * 1024) throw new InvalidOperationException("A cancelled binary stream exceeded its available credits.");
                    break;
                case "upload-paused": await uploadPaused.Task.WaitAsync(TimeSpan.FromSeconds(5)); break;
                case "upload-closed":
                    await uploadClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    if (!uploadToken.IsCancellationRequested) throw new InvalidOperationException("A browser upload abort did not cancel its native producer.");
                    break;
                default: throw new InvalidOperationException("Unknown transfer assertion.");
            }
            return "ok";
        });
        foreach (var endpoint in new[] { "transfer-items", "transfer-bytes", "transfer-upload", "transfer-check" }) builder.Permissions.AllowLocal(endpoint);
    }
    private async IAsyncEnumerable<string> Items(string mode, EndpointContext _, [EnumeratorCancellation] CancellationToken cancellation)
    {
        try
        {
            for (var index = 0; index < (mode == "finite" ? 5 : 32); index++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (mode == "error" && index == 2) throw new InvalidOperationException("Synthetic stream terminal failure.");
                if (mode == "paused" && Interlocked.Increment(ref produced) == 2) creditFull.TrySetResult();
                if (mode == "navigation")
                {
                    navigationToken = cancellation; NavigationStarted.TrySetResult();
                    if (index != 0) await Task.Delay(Timeout.Infinite, cancellation);
                }
                yield return "item" + index.ToString(CultureInfo.InvariantCulture) + " 한국어";
                await Task.Yield();
            }
        }
        finally
        {
            if (mode == "paused") creditClosed.TrySetResult();
            if (mode == "navigation") navigationClosed.TrySetResult();
        }
    }
    internal async Task VerifyNavigationAsync()
    {
        await navigationClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!navigationToken.IsCancellationRequested) throw new InvalidOperationException("Navigation retained a native stream's document lifetime.");
        Console.WriteLine("PASS: actual WK SDK stream credits/order/cancel, empty/large binary/upload bytes and navigation revocation");
    }
    private sealed class PatternStream(int length, Action<int>? read, Action? closed) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, length - position);
            for (var index = 0; index < count; index++) buffer[index] = (byte)(position + index);
            position += count; read?.Invoke(count); return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
        protected override void Dispose(bool disposing) { if (disposing) closed?.Invoke(); base.Dispose(disposing); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal const string Script = DuplexChecks.Script + """
        import {defineEndpoint,defineStreamEndpoint,defineBinaryEndpoint,defineUploadEndpoint} from '/netwiv-desktop.js';
        export async function runMacIpcTransfers(client) {
          const check = value => client.invoke(defineEndpoint('transfer-check'),value);
          await duplexChecks(client);
          const items = defineStreamEndpoint('transfer-items'), binary = defineBinaryEndpoint('transfer-bytes'), upload = defineUploadEndpoint('transfer-upload');
          const values=[];for await(const value of client.stream(items,'finite',{bufferSize:2}))values.push(value);
          if(values.join('|')!==Array.from({length:5},(_,i)=>`item${i} 한국어`).join('|'))throw Error('native JSON stream order');
          const failed=client.stream(items,'error',{bufferSize:1}),prefix=[];
          try{for await(const value of failed)prefix.push(value);throw Error('stream failure terminal absent');}
          catch(error){if(error.code!=='endpoint_failed')throw error;}
          if(prefix.join('|')!=='item0 한국어|item1 한국어')throw Error('stream failure terminal order');
          const paused=client.stream(items,'paused',{bufferSize:2});await check('paused');
          if((await paused.next()).value!=='item0 한국어')throw Error('native paused stream');await paused.return();await check('items-closed');
          for(const [argument,length] of [['empty',0],['large',196625]]){
            let count=0;for await(const bytes of client.binary(binary,argument,{bufferSize:2})){
              for(const byte of bytes){if(byte!==(count&255))throw Error('native binary fidelity');count++;}
            }if(count!==length)throw Error('native binary length');
          }
          const cancel=client.binary(binary,'cancel',{bufferSize:1});if((await cancel.next()).value.length!==49152)throw Error('native binary chunk');
          await cancel.return();await check('binary-closed');
          for(const length of [0,196625]){
            const source=(function*(){for(let start=0;start<length;start+=70001){const bytes=new Uint8Array(Math.min(70001,length-start));for(let i=0;i<bytes.length;i++)bytes[i]=(start+i)&255;yield bytes;}})();
            if(await client.upload(upload,String(length),source)!==String(length))throw Error('native upload result');
          }
          const abort=new AbortController();let pulls=0,closed=false;
          const source=(async function*(){try{while(true){pulls++;yield new Uint8Array(49152);}}finally{closed=true;}})();
          const uploading=client.upload(upload,'cancel',source,{signal:abort.signal});await check('upload-paused');
          if(pulls!==1)throw Error('native upload exceeded one unread credit');abort.abort();
          try{await uploading;throw Error('native upload abort accepted');}catch(error){if(error.code!=='cancelled')throw error;}
          await check('upload-closed');if(!closed)throw Error('native upload source not closed');
          const navigation=client.stream(items,'navigation',{bufferSize:1});if((await navigation.next()).value!=='item0 한국어')throw Error('native navigation stream');
          void navigation.next().catch(()=>{});
        }
        """;
}
