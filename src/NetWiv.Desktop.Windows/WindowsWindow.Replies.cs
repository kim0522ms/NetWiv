using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow
{
    private string? _activatedEpoch;
    private SharedReplies? _replies;
    private bool SupportsSharedReplies => _webView is IWebView17 && _environment is IEnvironment12;

    // Post only a blank mapping. A WebView can navigate between the native call and the
    // event, so the recipient must independently supply the active nonce and epoch first.
    private const string SharedReplyScript = """
        (() => {
          const host = this;
          if (host !== host.top) return;
          const webview = host.chrome.webview;
          let buffer, decoder, parts;
          function base64(bytes) {
            if (typeof bytes.toBase64 === 'function') return bytes.toBase64();
            let text = '';
            for (let i = 0; i < bytes.length; i += 8192)
              text += String.fromCharCode(...bytes.subarray(i, i + 8192));
            return btoa(text);
          }
          function release() {
            parts = decoder = undefined;
            if (buffer) { webview.releaseBuffer(buffer); buffer = undefined; }
          }
          host.addEventListener('pagehide', release, {once:true});
          webview.addEventListener('sharedbufferreceived', event => {
            const ticket = event.additionalData?.replyTicket;
            if (typeof ticket !== 'string') return;
            release();
            buffer = event.getBuffer();
            webview.postMessage({__netwivBufferReady:ticket, nonce:host.__NETWIV_DOCUMENT_NONCE__,
              epoch:host.__NETWIV_DESKTOP__?.epoch});
          });
          Object.defineProperty(host, '__NETWIV_TAKE_REPLY__', {value: () => {
            const bridge = host.__NETWIV_DESKTOP__;
            if (!buffer || !bridge?.active) return false;
            const header = new DataView(buffer).getUint32(0, true);
            const more = (header & 0x80000000) !== 0, size = header & 0x7fffffff;
            decoder ??= new TextDecoder('utf-8', {fatal:true});
            const bytes = new Uint8Array(buffer, 4, size);
            const text = more ? decoder.decode(bytes, {stream:true}) : decoder.decode(bytes);
            if (more) { (parts ??= []).push(text); return true; }
            if (parts) parts.push(text);
            const frame = JSON.parse(parts ? parts.join('') : text);
            parts = undefined;
            if (frame.epoch !== bridge.epoch) return false;
            if (frame.type === 'stream-item' && (frame.encoding === 'bytes' || frame.encoding === 'base64')) {
              const data = new Uint8Array(buffer, 4 + size, frame.length);
              // A stream consumer can retain any chunk beyond its credit and document lifetime.
              frame.data = frame.encoding === 'bytes' ? data.slice() : base64(data);
              delete frame.length;
            }
            bridge.receive(frame);
            return true;
          }});
        })();
        """;

    public bool AcceptsJson(int utf8ByteCount) => SupportsSharedReplies;

    public ValueTask DeliverJsonAsync(string epoch, string nonce, string prefix, SerializedJson value)
        => Replies(epoch, nonce).SendAsync(prefix, value.Utf8, value, default);

    public ValueTask DeliverBinaryAsync(GuardedBinaryDocumentChunk chunk) => DeliverBinaryAsync(chunk, this);

    private ValueTask DeliverBinaryAsync(GuardedBinaryDocumentChunk chunk, IWebViewHost target)
    {
        chunk.ValidateTarget(target);
        chunk.RequestCancellation.ThrowIfCancellationRequested();
        var id = JavaScriptEncoder.Default.Encode(chunk.RequestId);
        var epoch = chunk.DocumentEpoch;
        var nonce = chunk.DocumentNonce;
        if (!SupportsSharedReplies)
        {
            var prefix = $$"""{"type":"stream-item","version":1,"id":"{{id}}","epoch":"{{epoch}}","sequence":""" + "\"";
            var guard = $"if(this.__NETWIV_DOCUMENT_NONCE__==='{nonce}'){{this.__NETWIV_DESKTOP__?.receive(";
            var script = BinaryDeliveryBuffer.CreateString(guard + prefix, chunk.Sequence, chunk.Bytes);
            return EvaluateGuardedDocumentAsync(new GuardedDocumentScript(target, nonce, script), target);
        }
        var encoding = chunk.BinaryBytes ? "bytes" : "base64";
        var header = string.Create(CultureInfo.InvariantCulture,
            $$"""{"type":"stream-item","version":1,"id":"{{id}}","epoch":"{{epoch}}","sequence":"{{chunk.Sequence}}","encoding":"{{encoding}}","length":{{chunk.Bytes.Length}} }""");
        return Replies(epoch, nonce).SendAsync(header, chunk.Bytes, null, chunk.RequestCancellation);
    }

    private SharedReplies Replies(string epoch, string nonce)
    {
        ThrowIfClosed();
        if (_activatedNonce != nonce || _activatedEpoch != epoch) throw new OperationCanceledException();
        return _replies ??= new SharedReplies((IWebView17)_webView!, (IEnvironment12)_environment!, nonce, epoch);
    }

    // A single UI-thread-owned mapping per active document. Receipt of a copy, not the
    // application's stream credit, permits the next write. Script source is constant.
    private sealed class SharedReplies : IDisposable
    {
        // Keep one bounded mapping even for endpoints with a custom 64 MiB JSON limit.
        private const int Capacity = 256 * 1024 + 4096;
        private readonly IWebView17 view;
        private readonly ISharedBuffer mapping;
        private readonly nint address;
        private readonly string nonce, epoch, script;
        private readonly string ticket = Guid.NewGuid().ToString("N");
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly SemaphoreSlim writer = new(1, 1);
        private readonly ExecuteScriptCompletedHandler completed;
        private TaskCompletionSource? pending;
        private SerializedJson? finalJson;
        private int written;
        private bool releaseOnReceipt;
        private bool closed;

        internal SharedReplies(IWebView17 view, IEnvironment12 environment, string nonce, string epoch)
        {
            this.view = view;
            this.nonce = nonce;
            this.epoch = epoch;
            script = $"this.__NETWIV_DOCUMENT_NONCE__==='{nonce}'&&this.__NETWIV_DESKTOP__?.epoch==='{epoch}'&&this.__NETWIV_TAKE_REPLY__()";
            completed = new ExecuteScriptCompletedHandler(Complete);
            NativeMethods.Check(environment.CreateSharedBuffer(Capacity, out mapping));
            try
            {
                NativeMethods.Check(mapping.GetBuffer(out address));
                NativeMethods.Check(view.PostSharedBufferToScript(mapping, 0, $"{{\"replyTicket\":\"{ticket}\"}}"));
            }
            catch { Dispose(); throw; }
        }

        internal void Confirm(JsonElement message, JsonElement candidate)
        {
            if (candidate.ValueKind == JsonValueKind.String && candidate.ValueEquals(ticket)
                && message.TryGetProperty("nonce"u8, out var n) && n.ValueKind == JsonValueKind.String && n.ValueEquals(nonce)
                && message.TryGetProperty("epoch"u8, out var e) && e.ValueKind == JsonValueKind.String && e.ValueEquals(epoch))
                ready.TrySetResult();
        }

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
        internal async ValueTask SendAsync(string prefix, ReadOnlyMemory<byte> body, SerializedJson? json, CancellationToken cancellation)
        {
            await ready.Task.WaitAsync(cancellation);
            await writer.WaitAsync(cancellation);
            Task receipt;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                while (true)
                {
                    if (closed) throw new OperationCanceledException();
                    var copied = Write(prefix, body.Span, json is null);
                    releaseOnReceipt = copied == body.Length;
                    if (releaseOnReceipt)
                    {
                        json?.Dispose();
                        finalJson = json;
                    }
                    pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    receipt = pending.Task;
                    NativeMethods.Check(view.ExecuteScript(script, completed));
                    if (copied == body.Length) break;
                    // Only JSON can exceed the slot. Serialize its fragments through the
                    // same writer, resuming on the UI thread for each native call.
                    await receipt;
                    body = body[copied..];
                    prefix = "";
                }
            }
            catch
            {
                pending = null;
                finalJson = null;
                if (!closed) Clear();
                writer.Release();
                throw;
            }
            // Cancellation can release the caller's borrow after copying, but only
            // the final native receipt (or teardown) releases the mapping for reuse.
            await receipt.WaitAsync(cancellation).ConfigureAwait(false);
        }

        private unsafe int Write(string prefix, ReadOnlySpan<byte> body, bool binary)
        {
            var bytes = new Span<byte>((void*)address, Capacity);
            int count = Encoding.UTF8.GetBytes(prefix, bytes[4..]);
            int copied = Math.Min(body.Length, Capacity - 4 - count - 1);
            body[..copied].CopyTo(bytes[(4 + count)..]);
            bool more = copied != body.Length;
            if (!binary)
            {
                count += copied;
                if (!more) bytes[4 + count++] = (byte)'}';
            }
            written = 4 + count + (binary ? copied : 0);
            BinaryPrimitives.WriteInt32LittleEndian(bytes, more ? count | int.MinValue : count);
            return copied;
        }

        private unsafe void Clear()
        {
            new Span<byte>((void*)address, written).Clear();
            written = 0;
        }

        private unsafe int Complete(int error, nint result)
        {
            if (pending is not { } receipt) return 0;
            pending = null;
            Clear();
            finalJson?.Delivered();
            finalJson = null;
            if (releaseOnReceipt) writer.Release();
            if (error < 0) receipt.TrySetException(Marshal.GetExceptionForHR(error)!);
            else if (result != 0 && MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)result).SequenceEqual("true")) receipt.TrySetResult();
            else receipt.TrySetCanceled();
            return 0;
        }

        public void Dispose()
        {
            closed = true;
            finalJson = null;
            ready.TrySetCanceled();
            if (pending is { } receipt)
            {
                pending = null;
                if (releaseOnReceipt) writer.Release();
                receipt.TrySetCanceled();
            }
            if (written != 0) Clear();
            mapping.Close();
            Release(mapping);
        }
    }
}
