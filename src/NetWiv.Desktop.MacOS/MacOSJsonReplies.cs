using System.Buffers;
using System.Text.Encodings.Web;

namespace NetWiv.Desktop.MacOS;

internal sealed partial class MacOSWindowHost
{
    public bool AcceptsJson(int utf8ByteCount) => true;
    public ValueTask DeliverJsonAsync(string epoch, string nonce, string prefix, SerializedJson value) =>
        DeliverJsonAsync(epoch, nonce, prefix, value, this);

    internal ValueTask DeliverJsonAsync(string epoch, string nonce, string prefix, SerializedJson value, IWebViewHost target)
    {
        // Do not overtake a queued reparent, close, or execution lease check.
        if (!_backend.Dispatcher.CanContinueOnUiThread())
            return QueueJsonAsync(epoch, nonce, prefix, value, target);
        if (DeliverJsonOnUi(epoch, nonce, prefix, value, target) == 0)
            throw new InvalidOperationException("WKWebView refused the JSON reply.");
        return ValueTask.CompletedTask;
    }

    private ValueTask QueueJsonAsync(string epoch, string nonce, string prefix, SerializedJson value, IWebViewHost target) =>
        Mutate(() => DeliverJsonOnUi(epoch, nonce, prefix, value, target));

    private unsafe int DeliverJsonOnUi(string epoch, string nonce, string prefix, SerializedJson value, IWebViewHost target)
    {
        if (!ReferenceEquals((IWebViewHost?)childOwner ?? this, target))
            throw new ArgumentException("The reply belongs to a different WKWebView.", nameof(target));
        if (_native == 0 || _nonce != nonce || binaryEpoch != epoch) return 1;

        // Both identifiers are active N-format GUIDs. Recheck both inside WebKit too:
        // evaluation is asynchronous and a reparent can reuse a document nonce.
        const string start = "if(this.__NETWIV_DOCUMENT_NONCE__==='";
        const string check = "'&&this.__NETWIV_DESKTOP__?.epoch==='";
        const string receive = "'){this.__NETWIV_DESKTOP__.receive(";
        var body = value.Utf8.Span;
        // BoundedJson validates one JSON value. Simple strings are already safe literals.
        // Parse everything else as data, including custom objects with __proto__ keys.
        bool parse = body[0] != '"' || body.ContainsAnyExceptInRange((byte)0x20, (byte)0x7e);
        ReadOnlySpan<byte> open = parse ? "JSON.parse(\""u8 : default;
        ReadOnlySpan<byte> end = parse ? "\")});}\0"u8 : "});}\0"u8;
        int capacity = checked(start.Length + nonce.Length + check.Length + epoch.Length + receive.Length +
            prefix.Length + open.Length + body.Length + end.Length);
        while (true)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(capacity);
            try
            {
                int offset = BoundedJson.Utf8.GetBytes(start, buffer);
                offset += BoundedJson.Utf8.GetBytes(nonce, buffer.AsSpan(offset));
                offset += BoundedJson.Utf8.GetBytes(check, buffer.AsSpan(offset));
                offset += BoundedJson.Utf8.GetBytes(epoch, buffer.AsSpan(offset));
                offset += BoundedJson.Utf8.GetBytes(receive, buffer.AsSpan(offset));
                offset += BoundedJson.Utf8.GetBytes(prefix, buffer.AsSpan(offset));
                if (parse)
                {
                    open.CopyTo(buffer.AsSpan(offset));
                    offset += open.Length;
                    var status = JavaScriptEncoder.UnsafeRelaxedJsonEscaping.EncodeUtf8(body,
                        buffer.AsSpan(offset, buffer.Length - offset - end.Length), out _, out int written);
                    if (status == OperationStatus.DestinationTooSmall)
                    {
                        capacity = checked(buffer.Length * 2);
                        continue;
                    }
                    if (status != OperationStatus.Done) throw new InvalidOperationException("Invalid JSON reply encoding.");
                    offset += written;
                }
                else
                {
                    body.CopyTo(buffer.AsSpan(offset));
                    offset += body.Length;
                }
                end.CopyTo(buffer.AsSpan(offset));
                value.Dispose(); // Release serialization storage on the UI thread after the last copy.
                // stringWithUTF8String: copies synchronously before evaluateJavaScript: returns.
                int result;
                fixed (byte* script = buffer) result = AppleNative.WindowEvaluateUtf8(_native, script);
                if (result != 0) value.Delivered();
                return result;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
    }
}
