using System.Buffers;

namespace NetWiv.Desktop;

/// <summary>The host rechecks the document at delivery. Value is borrowed until completion.
/// The frame consists of the UTF-8 JSON prefix, the value and one closing brace.</summary>
internal interface IJsonDocumentHost
{
    bool AcceptsJson(int utf8ByteCount);
    ValueTask DeliverJsonAsync(string epoch, string documentNonce, string jsonPrefix, SerializedJson value);
}

internal readonly record struct JsonDelivery(string Guard, string Prefix, SerializedJson Value)
{
    private const string Suffix = "});}";

    internal ValueTask DeliverAsync(IWebViewHost host, string epoch, string nonce)
    {
        // Guard and prefix are JSON-escaped with the default encoder and contain ASCII only.
        if (host is IJsonDocumentHost json && json.AcceptsJson(Prefix.Length + Value.Utf8.Length + 1))
            return json.DeliverJsonAsync(epoch, nonce, Prefix, Value);
        if (host is IGuardedUtf8DocumentHost sink) return DeliverUtf8Async(host, sink, nonce);
        var operation = host.EvaluateDocumentAsync(new GuardedDocumentScript(host, nonce, CreateString()));
        if (operation.IsCompletedSuccessfully) Value.Delivered();
        return operation;
    }

    internal string CreateString()
    {
        var script = string.Create(Guard.Length + Prefix.Length + Value.CharacterCount + Suffix.Length, this,
            static (destination, state) =>
            {
                state.Guard.CopyTo(destination);
                state.Prefix.CopyTo(destination[state.Guard.Length..]);
                var body = destination[(state.Guard.Length + state.Prefix.Length)..];
                var count = BoundedJson.Utf8.GetChars(state.Value.Utf8.Span, body);
                Suffix.CopyTo(body[count..]);
            });
        Value.Dispose();
        return script;
    }

    private async ValueTask DeliverUtf8Async(IWebViewHost host, IGuardedUtf8DocumentHost sink, string nonce)
    {
        var body = Value.Utf8;
        var length = checked(Guard.Length + Prefix.Length + body.Length + Suffix.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        var script = new GuardedUtf8DocumentScript(host, nonce, buffer.AsMemory(0, length));
        try
        {
            var offset = BoundedJson.Utf8.GetBytes(Guard, buffer);
            offset += BoundedJson.Utf8.GetBytes(Prefix, buffer.AsSpan(offset));
            body.Span.CopyTo(buffer.AsSpan(offset));
            BoundedJson.Utf8.GetBytes(Suffix, buffer.AsSpan(offset + body.Length));
            Value.Dispose();
            await sink.EvaluateDocumentAsync(script).ConfigureAwait(false);
            Value.Delivered();
        }
        finally
        {
            script.Expire();
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
