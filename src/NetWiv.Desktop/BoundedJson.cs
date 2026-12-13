using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text;

namespace NetWiv.Desktop;

public enum EndpointPayloadKind { Request, Response }

/// <summary>A bounded endpoint payload exceeded its configured UTF-8 or buffered body limit.</summary>
public sealed class PayloadTooLargeException : Exception
{
    public EndpointPayloadKind Kind { get; }
    public int LimitBytes { get; }

    internal PayloadTooLargeException(EndpointPayloadKind kind, int limit)
        : base($"Endpoint {kind} exceeds the {limit} byte limit.")
        => (Kind, LimitBytes) = (kind, limit);
}

internal static class BoundedJson
{
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal static JsonElement Serialize<T>(T value, JsonTypeInfo<T> metadata, int limit)
    {
        using var payload = SerializePayload(value, metadata, limit, EndpointPayloadKind.Request);
        using var document = JsonDocument.Parse(payload.Utf8);
        return document.RootElement.Clone();
    }

    internal static SerializedJson SerializePayload<T>(T value, JsonTypeInfo<T> metadata, int limit, EndpointPayloadKind kind = EndpointPayloadKind.Response)
    {
        var buffer = new Buffer(limit, kind);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer)) JsonSerializer.Serialize(writer, value, metadata);
            var reader = new Utf8JsonReader(buffer.Written.Span, new JsonReaderOptions { MaxDepth = 64 });
            if (!reader.Read()) throw new JsonException("An endpoint must serialize one JSON value.");
            do { ValidateEscapedString(ref reader); } while (reader.Read());
            return new SerializedJson(buffer, Utf8.GetCharCount(buffer.Written.Span));
        }
        catch { buffer.Dispose(); throw; }
    }

    private static void ValidateEscapedString(ref Utf8JsonReader reader)
    {
        // The old JsonElement.WriteTo path unescaped strings before emitting them. Keep its
        // rejection of lone UTF-16 surrogate escapes from custom raw-value converters.
        if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName)
            || !reader.ValueIsEscaped || reader.ValueSpan.IndexOf("\\u"u8) < 0) return;
        var scratch = ArrayPool<byte>.Shared.Rent(reader.ValueSpan.Length);
        try { reader.CopyString(scratch); }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
    }

    internal sealed class Buffer(int limit, EndpointPayloadKind kind = EndpointPayloadKind.Response) : IBufferWriter<byte>, IDisposable
    {
        private byte[] bytes = ArrayPool<byte>.Shared.Rent(Math.Min(256, limit));
        private int count;
        internal ReadOnlyMemory<byte> Written => bytes.Length != 0 ? bytes.AsMemory(0, count) : throw new ObjectDisposedException(nameof(Buffer));
        public void Advance(int size)
        {
            if (size < 0 || size > bytes.Length - count || size > limit - count) throw new PayloadTooLargeException(kind, limit);
            count += size;
        }
        public Memory<byte> GetMemory(int sizeHint = 0) { Ensure(sizeHint); return bytes.AsMemory(count); }
        public Span<byte> GetSpan(int sizeHint = 0) { Ensure(sizeHint); return bytes.AsSpan(count); }
        private void Ensure(int sizeHint)
        {
            sizeHint = Math.Max(1, sizeHint);
            // Utf8JsonWriter requests up to six bytes per UTF-16 character before it
            // knows the escaped output size. Bound that scratch space separately;
            // Advance enforces the actual serialized-byte limit.
            var scratchLimit = Math.Max(4096, checked(limit * 7));
            if (sizeHint > scratchLimit - count) throw new PayloadTooLargeException(kind, limit);
            if (sizeHint > bytes.Length - count)
            {
                var replacement = ArrayPool<byte>.Shared.Rent(Math.Min(scratchLimit, Math.Max(bytes.Length * 2, count + sizeHint)));
                bytes.AsSpan(0, count).CopyTo(replacement);
                ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
                bytes = replacement;
            }
        }
        public void Dispose()
        {
            var returned = Interlocked.Exchange(ref bytes, Array.Empty<byte>());
            // Writers can hold unadvanced bytes when a converter throws. Clear the entire rental.
            if (returned.Length != 0) ArrayPool<byte>.Shared.Return(returned, clearArray: true);
        }
    }
}

/// <summary>One owned serialization rental. No pooled memory escapes into an asynchronous native call.</summary>
internal sealed class SerializedJson(BoundedJson.Buffer buffer, int characterCount) : IDisposable
{
    private BoundedJson.Buffer? owner = buffer;
    internal ReadOnlyMemory<byte> Utf8 => owner?.Written ?? throw new ObjectDisposedException(nameof(SerializedJson));
    internal int CharacterCount { get; } = characterCount;
    public void Dispose() => Interlocked.Exchange(ref owner, null)?.Dispose();
}
