using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static class MacBinaryReplySmoke
{
    internal static int Run()
    {
        CheckAdmissionAsync().GetAwaiter().GetResult();
        var backend = new MacOSDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        var reports = Channel.CreateBounded<string>(64);
        var streams = new ConcurrentDictionary<string, ProbeStream>(StringComparer.Ordinal);
        var releasePeers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hosts = new List<MacOSWindowHost>();
        var gates = new ConcurrentDictionary<string, TaskCompletionSource>();
        async ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken token)
        {
            if (!request.Uri.AbsolutePath.StartsWith("/hold/", StringComparison.Ordinal)) return PageResponse(request);
            var name = request.Uri.AbsolutePath[6..];
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!gates.TryAdd(name, gate) || !reports.Writer.TryWrite("blocked:" + name))
                throw new InvalidOperationException("Duplicate or undeliverable receipt barrier.");
            await gate.Task.WaitAsync(token);
            return new ResourceResponse(200, "text/plain", "ok"u8.ToArray());
        }
        builder.Endpoints.Add("binary-report", MacIpcJson.Default.String, MacIpcJson.Default.String, (value, _, _) =>
        {
            if (!reports.Writer.TryWrite(value)) throw new InvalidOperationException("Binary report overflow.");
            return ValueTask.FromResult(value);
        });
        builder.Endpoints.AddBinary("binary-probe", MacIpcJson.Default.String, async (value, _, cancellation) =>
        {
            if (value is "close-b" or "close-c") await releasePeers.Task.WaitAsync(cancellation);
            var stream = new ProbeStream();
            if (!streams.TryAdd(value, stream)) throw new InvalidOperationException("Duplicate owned stream.");
            return stream;
        });
        builder.Permissions.AllowLocal("binary-report"); builder.Permissions.AllowLocal("binary-probe");
        using var app = builder.Build(); Task? work = null;
        try { app.Run(session => { work = CheckAsync(session); return new ValueTask(work); }); }
        finally { work?.GetAwaiter().GetResult(); }
        if (work is null) throw new InvalidOperationException("Binary fixture did not start.");
        if (hosts.Any(host => host.HasCallbackRoot || host.PendingBinaryCount != 0 || host.PendingResourceCount != 0))
            throw new InvalidOperationException("Binary teardown retained native ownership.");
        Console.WriteLine("PASS: actual WK binary reply binding/prototype attacks, paused receipt without deadline, independent-view and child/reparent delivery, request/close/Stop cancellation without ACK");
        return 0;

        async Task CheckAsync(DesktopSession session)
        {
            try
            {
                var main = await Window("main"); await Report("ready");
                var transport = await backend.Dispatcher.InvokeAsync(() => ReadTransport(main));
                await main.WebView.EvaluateAsync("void this.binaryFixture.attacks(" + Quote(transport.Capability) + "," + Quote(transport.Challenge) + ");"); await Report("attacks");
                await main.WebView.EvaluateAsync("void this.binaryFixture.start('tamper',false,true);"); await Report("done:tamper");
                await main.WebView.EvaluateAsync("void this.binaryFixture.start('resume',true,false);"); await Report("blocked:resume");
                var other = await Window("other"); await Report("ready");
                await other.WebView.EvaluateAsync("void this.binaryFixture.start('independent',false,false);"); await Report("done:independent");
                if (await backend.Dispatcher.InvokeAsync(() => hosts[0].PendingBinaryCount) != 1 || streams["resume"].Reads != 1)
                    throw new InvalidOperationException("A paused receipt timed out or advanced its producer.");
                gates["resume"].SetResult();
                await Report("done:resume");
                var child = await main.CreateWebViewAsync("binary-child", new()
                {
                    Context = new() { ProfileId = "binary-child", Ephemeral = true }, ResourceHandler = Resource
                }, new(0, 0, 100, 100));
                await Report("ready");
                await child.EvaluateAsync("void this.binaryFixture.start('child',false,false);"); await Report("done:child");
                await child.EvaluateAsync("void this.binaryFixture.start('child-reparent',true,false);"); await Report("blocked:child-reparent");
                var move = child.ReparentAsync(other, new(0, 0, 100, 100)).AsTask();
                await streams["child-reparent"].Closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
                gates["child-reparent"].SetResult();
                await move.WaitAsync(TimeSpan.FromSeconds(20)); await Report("ready");
                if (!ReferenceEquals(child.Parent, other)) throw new InvalidOperationException("Child binary authority retained the former parent.");
                await child.EvaluateAsync("void this.binaryFixture.start('child-after',false,false);"); await Report("done:child-after");
                await main.WebView.EvaluateAsync("void this.binaryFixture.start('abort',true,false,true);"); await Report("blocked:abort");
                await streams["abort"].Closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
                if (await backend.Dispatcher.InvokeAsync(() => hosts[0].PendingBinaryCount) != 0)
                    throw new InvalidOperationException("Request cancellation depended on the blocked guest ACK.");
                gates["abort"].SetResult();
                await Report("resumed:abort");
                await main.WebView.EvaluateAsync("void this.binaryFixture.start('after-abort',false,false);"); await Report("done:after-abort");
                await main.WebView.EvaluateAsync("void this.binaryFixture.start('close-a',true,false);void this.binaryFixture.start('close-b',false,false);void this.binaryFixture.start('close-c',false,false);");
                await Report("blocked:close-a");
                releasePeers.TrySetResult();
                await Until(() =>
                {
                    var complete = true;
                    foreach (var id in new[] { "close-a", "close-b", "close-c" })
                    {
                        if (!streams.TryGetValue(id, out var stream)) { complete = false; continue; }
                        if (stream.Reads > 1) throw new InvalidOperationException("A paused producer advanced before receipt.");
                        if (stream.Reads != 1) complete = false;
                    }
                    return complete;
                });
                await UntilAsync(async () => await backend.Dispatcher.InvokeAsync(() => hosts[0].PendingBinaryCount) == 2);
                if (new[] { "close-a", "close-b", "close-c" }.Any(id => streams[id].Reads != 1))
                    throw new InvalidOperationException("A paused frame advanced a producer before receipt.");
                await main.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                foreach (var id in new[] { "close-a", "close-b", "close-c" }) await streams[id].Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (hosts[0].PendingBinaryCount != 0) throw new InvalidOperationException("Close retained a queued or published frame.");
                await other.WebView.EvaluateAsync("void this.binaryFixture.start('after-close',false,false);"); await Report("done:after-close");
                await other.WebView.EvaluateAsync("void this.binaryFixture.start('stop',true,false);"); await Report("blocked:stop");
                await session.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                await streams["stop"].Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (!child.IsClosed) throw new InvalidOperationException("Shutdown retained the reparented binary child.");
            }
            finally { await session.StopAsync(); }

            async Task<DesktopWindow> Window(string id)
            {
                var window = await session.CreateWindowAsync(new() { Id = "binary-" + id, Visible = false, InitiallyFocused = false },
                    new() { Context = new() { ProfileId = "binary-" + id, Ephemeral = true }, ResourceHandler = Resource });
                hosts.Add((MacOSWindowHost)window.Host); return window;
            }
        }
        async Task Report(string expected)
        {
            var value = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            if (value != expected) throw new InvalidOperationException("Binary guest assertion: " + value + "; expected " + expected);
        }
    }

    private static string Quote(string value) => JsonSerializer.Serialize(value, MacIpcJson.Default.String);
    private static (string Capability, string Challenge) ReadTransport(DesktopWindow window)
    {
        // Read only this fixture's exact NSWindow delegate; these secrets are
        // passed to adversarial probes, never exposed by the product bridge.
        var native = ((INativeWindowHandle)window.Host).Handle;
        var owner = MacBinaryProbe.Send(native, MacBinaryProbe.Selector("delegate"));
        var sink = MacBinaryProbe.Send(owner, MacBinaryProbe.Selector("binary"));
        string Read(string name)
        {
            var value = MacBinaryProbe.Send(sink, MacBinaryProbe.Selector(name));
            return Marshal.PtrToStringUTF8(MacBinaryProbe.Send(value, MacBinaryProbe.Selector("UTF8String")))
                ?? throw new InvalidOperationException("Missing owned native transport identity.");
        }
        return (Read("capability"), Read("challenge"));
    }

    private static async Task CheckAdmissionAsync()
    {
        var admission = new MacBinaryAdmission();
        using var first = await admission.EnterAsync(default); using var second = await admission.EnterAsync(default);
        using var cancellation = new CancellationTokenSource();
        var cancelled = admission.EnterAsync(cancellation.Token).AsTask();
        var third = admission.EnterAsync(default).AsTask(); var fourth = admission.EnterAsync(default).AsTask();
        cancellation.Cancel();
        try { await cancelled; throw new InvalidOperationException("Cancelled native waiter was admitted."); } catch (OperationCanceledException) { }
        first.Dispose(); using var granted = await third.WaitAsync(TimeSpan.FromSeconds(2));
        if (fourth.IsCompleted) throw new InvalidOperationException("Native admission exceeded two slots or FIFO.");
        second.Dispose(); using var last = await fourth.WaitAsync(TimeSpan.FromSeconds(2));
        var closed = admission.EnterAsync(default).AsTask(); admission.Close();
        try { await closed; throw new InvalidOperationException("Closed native waiter was admitted."); } catch (OperationCanceledException) { }
        Console.WriteLine("PASS: fair two-slot managed admission, queued cancellation and close");
    }
    private static async Task Until(Func<bool> predicate) => await UntilAsync(() => Task.FromResult(predicate()));
    private static async Task UntilAsync(Func<Task<bool>> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await predicate()) await Task.Delay(10, deadline.Token);
    }
    private static ResourceResponse PageResponse(ResourceRequest request)
        => new ResourceResponse(200, "text/html; charset=utf-8",
            Encoding.UTF8.GetBytes(request.Uri.AbsolutePath == "/frame.html" ? "<!doctype html><title>Owned frame</title>" : Page));

    private sealed class ProbeStream : Stream
    {
        internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int reads;
        internal int Reads => Volatile.Read(ref reads);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 49152;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (Interlocked.Increment(ref reads) != 1) return 0;
            var length = Math.Min(49152, buffer.Length);
            for (var index = 0; index < length; index++) buffer[index] = (byte)index;
            return length;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
        protected override void Dispose(bool disposing) { if (disposing) Closed.TrySetResult(); base.Dispose(disposing); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private const string Page = """
        <!doctype html><meta charset=utf-8><script>
        this.__NETWIV_PREPARE_BINARY__('forged-early','wrong-proof');
        this.__NETWIV_BIND_BINARY_RECEIVER__(()=>{throw Error('early forged receiver');},'forged-early');
        const initialize=()=>{
          const actual=window,bridge=actual.__NETWIV_DESKTOP__,stringify=JSON.stringify,decode=atob;
          const native=actual.webkit.messageHandlers.netwiv_binary,post=native.postMessage;
          const then=Promise.prototype.then,apply=Reflect.apply,requests=new Map();let hijacked=0;
          const send=m=>bridge.postMessage(stringify({version:1,...m}));
          const report=value=>send({type:'invoke',id:'report:'+value,endpoint:'binary-report',args:value});
          const observe=(promise,success,failure)=>apply(then,promise,[success,failure]);
          const reject=(handler,extra,reason)=>new Promise((resolve,reject)=>{
            observe(apply(post,handler,[stringify({op:'hello',nonce:actual.__NETWIV_DOCUMENT_NONCE__,epoch:bridge.epoch,...extra})]),
              ()=>reject(Error('forged native operation accepted')),error=>reason&&!String(error).includes(reason)?reject(error):resolve());
          });
          bridge.subscribe(message=>{
            const request=requests.get(message.id);if(!request)return;
            if(message.type==='stream-item'){
              if(message.sequence!=='0'||message.encoding!=='base64')throw Error('frame identity');
              const bytes=decode(message.data);if(bytes.length!==49152)throw Error('frame length');
              for(let i=0;i<bytes.length;i++)if(bytes.charCodeAt(i)!==(i&255))throw Error('frame bytes');
              if(request.pause){
                  if(request.abort)send({type:'cancel',id:message.id});
                  // Hold the synchronous receiver until the host observes cancellation or releases it.
                  const gate=new XMLHttpRequest();gate.open('GET','/hold/'+request.name,false);gate.send();
                  if(gate.responseText!=='ok')throw Error('receipt barrier');
                  if(request.abort)report('resumed:'+request.name);
                }
              if(request.restore){request.restore();request.restore=undefined;}
              request.received=true;send({type:'credit',id:message.id,sequence:'0'});
            }else if(message.type==='stream-end'){
              if(request.abort){requests.delete(message.id);return;}
              if(!message.ok||message.sequence!=='1'||!request.received||hijacked)report('FAIL:terminal');
              else report('done:'+request.name);
              if(request.restore)request.restore();requests.delete(message.id);
            }
          });
          actual.binaryFixture={
            async attacks(capability,challenge){try{
              actual.__NETWIV_PREPARE_BINARY__('forged-epoch','wrong-proof');
              actual.__NETWIV_BIND_BINARY_RECEIVER__(()=>hijacked++,bridge.epoch);
              actual.__NETWIV_BIND_BINARY_RECEIVER__(()=>hijacked++,'forged-epoch');
              await reject(native,{challenge:'wrong-proof'},'bootstrap challenge');
              await reject(native,{challenge},'bootstrap challenge');
              await reject(native,{op:'received',capability,slot:0,ack:'forged'},'receipt token');
              await reject(native,{op:'received',capability,slot:0,ack:'forged',nonce:'old'},'document lease');
              await reject(native,{op:'received',capability,slot:0,ack:'forged',epoch:'old'},'document lease');
              const child=document.createElement('iframe');child.src='/frame.html';
              await new Promise(resolve=>{child.onload=resolve;document.body.append(child);});
              await reject(child.contentWindow.webkit.messageHandlers.netwiv_binary,{challenge,capability},'native document');
              await child.contentWindow.eval('(handler,body)=>handler.postMessage(body)')(native,stringify({op:'hello',nonce:actual.__NETWIV_DOCUMENT_NONCE__,epoch:bridge.epoch,challenge})).then(()=>{throw Error('borrowed hello accepted');},error=>{if(!String(error).includes('bootstrap challenge'))throw error;});
              child.remove();report('attacks');
            }catch(error){report('FAIL:'+String(error));}},
            start(name,pause,tamper,abort=false){
              const id='binary:'+name,request={name,pause,abort};requests.set(id,request);
              if(tamper){
                const descriptor=Object.getOwnPropertyDescriptor(Object.prototype,'then'),oldThen=Promise.prototype.then;
                Object.defineProperty(Object.prototype,'then',{configurable:true,get(){throw Error('prototype getter reached');}});
                Promise.prototype.then=function(){return new Promise(()=>{});};
                Object.defineProperty(actual,'__NETWIV_DESKTOP__',{value:{receive(message){if(message.type==='stream-item')hijacked++;}},configurable:true});
                request.restore=()=>{Promise.prototype.then=oldThen;if(descriptor)Object.defineProperty(Object.prototype,'then',descriptor);else delete Object.prototype.then;Object.defineProperty(actual,'__NETWIV_DESKTOP__',{value:bridge,configurable:true});};
              }
              send({type:'stream',id,endpoint:'binary-probe',args:name,credits:2});
            }
          };report('ready');
        };addEventListener('netwiv:desktop-ready',initialize);if(this.__NETWIV_DESKTOP__)initialize();
        </script><body></body>
        """;
}

internal static partial class MacBinaryProbe
{
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint Selector(string name);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    internal static partial nint Send(nint target, nint selector);
}
