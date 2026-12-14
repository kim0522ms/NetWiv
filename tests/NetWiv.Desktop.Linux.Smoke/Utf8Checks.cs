using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static class Utf8Checks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        var reports = new ConcurrentDictionary<string, Channel<string>>();
        var held = new ConcurrentDictionary<string, HeldStream>();
        Channel<string> Reports(string id) => reports.GetOrAdd(id, _ => Channel.CreateBounded<string>(16));
        builder.Endpoints.Add("utf8-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
        {
            if (!Reports(context.WebViewId).Writer.TryWrite(value)) throw new InvalidOperationException("Unexpected binary report overflow.");
            return ValueTask.FromResult(value);
        });
        builder.Endpoints.AddBinary("utf8-bytes", SmokeJson.Default.String, (mode, context, cancellation) =>
        {
            HeldStream? owner = mode == "held" ? held.GetOrAdd(context.WebViewId, _ => new()) : null;
            return ValueTask.FromResult<Stream>(new Bytes(mode, owner, cancellation));
        });
        builder.Permissions.AllowLocal("utf8-report"); builder.Permissions.AllowLocal("utf8-bytes");
        using var app = builder.Build();
        Task? work = null;
        app.Run(session => { work = CheckAsync(session); return new ValueTask(work); });
        (work ?? throw new InvalidOperationException("The UTF8 fixture did not start.")).GetAwaiter().GetResult();
        Require(backend.IsNativeStateReleased && LinuxWindow.CallbackRootCount == 0, "UTF8 evaluation retained native callback owners after stop.");
        Console.WriteLine("PASS: native guarded UTF8 main/child concurrent binary, queued reparent fence, error/cancel and native finish drain");

        async Task CheckAsync(DesktopSession session)
        {
            try
            {
                var source = await session.CreateWindowAsync(new() { Id = "utf8-source", Visible = false }, Options);
                var destination = await session.CreateWindowAsync(new() { Id = "utf8-destination", Visible = false }, Options);
                await Report(source.WebView, "ready"); await Report(destination.WebView, "ready");
                var releaseRenderer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var childOptions = Options with
                {
                    ResourceHandler = async (request, token) =>
                    {
                        if (request.Uri.AbsolutePath != "/hold") return await Options.ResourceHandler!(request, token);
                        await releaseRenderer.Task.WaitAsync(token);
                        return new ResourceResponse(200, "text/plain", "ok"u8.ToArray());
                    }
                };
                var child = await source.CreateWebViewAsync("utf8-child", childOptions, new(0, 0, 240, 180));
                await Report(child, "ready");
                Require(source.WebView.Host is IGuardedUtf8DocumentHost && child.Host is IGuardedUtf8DocumentHost,
                    "The native main/child hosts did not expose the optional UTF8 path.");

                var nativeChild = (IChildWebViewHost)child.Host;
                var nonce = await Read(child, "this.__NETWIV_DOCUMENT_NONCE__");
                var bytes = Guard(nonce, "this.staleNativeMove=true;");
                var stale = new GuardedUtf8DocumentScript(child.Host, nonce, bytes);
                Task? moving = null, delivery = null;
                try
                {
                    // Both native operations are queued from the same UI turn:
                    // the move runs first, while the sink captured the prior native generation.
                    await session.Dispatcher.InvokeAsync(() =>
                    {
                        moving = nativeChild.ReparentAsync(destination.Host, new(0, 0, 240, 180)).AsTask();
                        delivery = ((IGuardedUtf8DocumentHost)child.Host).EvaluateDocumentAsync(stale).AsTask();
                        return true;
                    });
                    await moving!;
                    try { await delivery!; throw new InvalidOperationException("A queued binary frame crossed native reparent."); }
                    catch (OperationCanceledException) { }
                    Require(await Read(child, "this.staleNativeMove===true") == "false", "The stale native frame executed after reparent.");
                }
                finally
                {
                    await Drain(delivery, child);
                    stale.Expire(); CryptographicOperations.ZeroMemory(bytes);
                    // This white-box native-host test restores its parent before using the
                    // public managed ownership graph or reactivating document authority.
                    if (!child.IsClosed)
                    {
                        await nativeChild.ReparentAsync(source.Host, new(0, 0, 240, 180));
                        await nativeChild.RefreshDocumentAsync();
                    }
                }
                Require(await Read(child, "this.__NETWIV_DOCUMENT_NONCE__") == nonce, "The reparent fixture replaced its document instead of testing the native generation fence.");
                await Evaluate(child, nonce, "this.freshNativeMove='native 한국어';");
                Require(await Read(child, "this.freshNativeMove") == "native 한국어", "A new UTF8 borrow failed after native reparent.");
                Console.WriteLine("PASS: queued native UTF8 reparent rejects old generation and admits a fresh same-document borrow");
                try { await Evaluate(source.WebView, await Read(source.WebView, "this.__NETWIV_DOCUMENT_NONCE__"), "throw new Error('synthetic UTF8 failure');"); throw new InvalidOperationException("A failed UTF8 evaluation completed successfully."); }
                catch (InvalidOperationException error) when (error.Message == "WebKit JavaScript evaluation failed.") { }

                foreach (var view in new[] { source.WebView, child }) await view.EvaluateAsync("void this.utf8Fixture.run().catch(error=>this.utf8Fixture.report('error:'+String(error)));");
                await Task.WhenAll(Report(source.WebView, "bytes"), Report(child, "bytes"));
                Console.WriteLine("PASS: main/child concurrent native UTF8 binary bytes, empty streams and source failures");
                foreach (var view in new[] { source.WebView, child })
                {
                    await view.EvaluateAsync("void this.utf8Fixture.pause().catch(error=>this.utf8Fixture.report('error:'+String(error)));");
                    await Report(view, "held");
                    await view.NavigateAsync(new Uri(session.LocalAssetBase, "after.html"));
                    await Report(view, "ready");
                    var cancelled = await held[view.Id].Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Require(cancelled && held[view.Id].Read <= 2 * 49152,
                        "Navigation binary state: cancelled=" + cancelled + ", bytes=" + held[view.Id].Read + ", view=" + view.Id);
                }
                Console.WriteLine("PASS: native UTF8 binary navigation cancels paused producers within issued credits");
                var busyNonce = await Read(child, "this.__NETWIV_DOCUMENT_NONCE__");
                var busyBytes = Guard(busyNonce, "this.__NETWIV_DESKTOP__.postMessage(JSON.stringify({version:1,type:'invoke',id:'utf8-busy',endpoint:'utf8-report',args:'busy'}));const gate=new XMLHttpRequest();gate.open('GET','/hold',false);gate.send();");
                var busy = new GuardedUtf8DocumentScript(child.Host, busyNonce, busyBytes);
                Task? busyDelivery = null;
                try
                {
                    busyDelivery = ((IGuardedUtf8DocumentHost)child.Host).EvaluateDocumentAsync(busy).AsTask();
                    await Report(child, "busy");
                    await child.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(8));
                    try { await busyDelivery.WaitAsync(TimeSpan.FromSeconds(8)); throw new InvalidOperationException("A closed busy UTF8 evaluation succeeded."); }
                    catch (OperationCanceledException) { }
                }
                finally { releaseRenderer.TrySetResult(); await Drain(busyDelivery, child); busy.Expire(); CryptographicOperations.ZeroMemory(busyBytes); }
                await source.CloseAsync(); await destination.CloseAsync();
            }
            finally { await session.StopAsync(); }
        }
        async Task Report(DesktopWebView view, string expected)
        {
            var actual = await Reports(view.Id).Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            Require(actual == expected, "Unexpected native UTF8 browser assertion: " + actual);
        }
    }

    private static readonly WebViewOptions Options = new()
    {
        ResourceHandler = (request, _) => ValueTask.FromResult(request.Uri.AbsolutePath == "/netwiv-desktop.js"
            ? new ResourceResponse(200, "text/javascript", Fixtures.Sdk)
            : Fixtures.Modules.TryGetValue(request.Uri.AbsolutePath, out var module)
                ? new ResourceResponse(200, "text/javascript", module)
                : new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(Page)))
    };
    private static byte[] Guard(string nonce, string script) => Encoding.UTF8.GetBytes("if(this.__NETWIV_DOCUMENT_NONCE__==="
        + JsonSerializer.Serialize(nonce, SmokeJson.Default.String) + "){" + script + "}");
    private static async Task Evaluate(DesktopWebView view, string nonce, string script)
    {
        var bytes = Guard(nonce, script);
        var borrow = new GuardedUtf8DocumentScript(view.Host, nonce, bytes);
        try { await ((IGuardedUtf8DocumentHost)view.Host).EvaluateDocumentAsync(borrow); }
        finally { borrow.Expire(); CryptographicOperations.ZeroMemory(bytes); }
    }
    private static Task<string> Read(DesktopWebView view, string script)
    {
        var native = view.Host is LinuxWindow window ? window : ((LinuxWindow.LinuxChildWebView)view.Host).State;
        return ReadAsync();
        async Task<string> ReadAsync() => await await view.Dispatcher.InvokeAsync(() => native.EvaluateOnUi(script));
    }
    private static void Require(bool value, string error) { if (!value) throw new InvalidOperationException(error); }
    private static async Task Drain(Task? delivery, DesktopWebView owner)
    {
        if (delivery is null) return;
        if (!delivery.IsCompleted && !owner.IsClosed)
            try { await owner.CloseAsync(); } catch { /* Preserve the original fixture failure. */ }
        // A failed assertion must still preserve the borrowed bytes until actual native
        // completion. The outer process watchdog bounds a renderer that never returns.
        try { await delivery; } catch { /* Observe the submitted operation before wiping. */ }
    }
    private sealed class HeldStream
    {
        internal int Read;
        internal readonly TaskCompletionSource<bool> Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Bytes(string mode, HeldStream? owner, CancellationToken cancellation) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => mode == "empty" ? 0 : mode == "held" ? 4 * 1024 * 1024 : mode == "odd" ? 98309 : 196625;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (mode == "error" && position >= 49152) throw new IOException("Synthetic binary source failure.");
            var count = (int)Math.Min(buffer.Length, Length - position);
            for (var index = 0; index < count; index++) buffer[index] = (byte)(position + index + (mode == "odd" ? 17 : 0));
            position += count;
            if (owner is not null) Interlocked.Add(ref owner.Read, count);
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(Read(buffer.Span)); }
        protected override void Dispose(bool disposing) { if (disposing) owner?.Closed.TrySetResult(cancellation.IsCancellationRequested); base.Dispose(disposing); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
    private const string Page = """
        <!doctype html><script type=module>
        import {connectDesktopClient,defineBinaryEndpoint,defineEndpoint} from '/netwiv-desktop.js';
        const endpoint=defineBinaryEndpoint('utf8-bytes');
        const report=async value=>(await connectDesktopClient()).invoke(defineEndpoint('utf8-report'),value);
        globalThis.utf8Fixture={report,async run(){
          const client=await connectDesktopClient();
          const consume=async(mode,length,seed)=>{let count=0;for await(const chunk of client.binary(endpoint,mode,{bufferSize:2})){
            for(const value of chunk){if(value!==((count+seed)&255))throw Error('concurrent native binary bytes');count++;}}
            if(count!==length)throw Error('native binary length');};
          await Promise.all([consume('large',196625,0),consume('odd',98309,17),consume('empty',0,0)]);
          try{for await(const chunk of client.binary(endpoint,'error',{bufferSize:1})){}throw Error('binary source error accepted');}
          catch(error){if(error.code!=='endpoint_failed')throw error;}
          await report('bytes');
        },async pause(){
          const client=await connectDesktopClient(),iterator=client.binary(endpoint,'held',{bufferSize:1});
          if((await iterator.next()).value.length!==49152)throw Error('paused native binary chunk');
          globalThis.utf8Fixture.paused=iterator;await report('held');
        }};
        await report('ready');
        </script>
        """;
}
