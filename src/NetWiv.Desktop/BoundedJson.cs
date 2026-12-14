using System.Buffers;
using System.Text.Encodings.Web;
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
    private static readonly SearchValues<char> PlainAscii = SearchValues.Create(
        Enumerable.Range(0, 128).Where(c => !JavaScriptEncoder.Default.WillEncode(c)).Select(c => (char)c).ToArray());

    private static bool DefaultString<T>(JsonTypeInfo<T> metadata) =>
        ReferenceEquals(metadata.Converter, JsonMetadataServices.StringConverter) &&
        metadata.IsReadOnly && metadata.SerializeHandler is null && metadata.Options.Encoder is null &&
        metadata.Options.ReferenceHandler is null;

    internal static T? Deserialize<T>(JsonElement json, JsonTypeInfo<T> metadata)
    {
        // The envelope parser has already validated token boundaries and nesting.
        if (json.ValueKind != JsonValueKind.String || !DefaultString(metadata)) return json.Deserialize(metadata);
        try { return (T)(object)json.GetString()!; }
        catch (InvalidOperationException error) { throw new JsonException("Invalid JSON string.", error); }
    }

    internal static JsonElement Serialize<T>(T value, JsonTypeInfo<T> metadata, int limit)
    {
        using var payload = SerializePayload(value, metadata, limit, EndpointPayloadKind.Request);
        using var document = JsonDocument.Parse(payload.Utf8);
        return document.RootElement.Clone();
    }

    internal static SerializedJson SerializePayload<T>(T value, JsonTypeInfo<T> metadata, int limit, EndpointPayloadKind kind = EndpointPayloadKind.Response)
    {
        // A plain default string is already validated JSON content. Reserve its exact
        // length instead of the writer's worst-case scratch space for escaping.
        if (typeof(T) == typeof(string) && value is string text && DefaultString(metadata) &&
            !text.AsSpan().ContainsAnyExcept(PlainAscii))
        {
            if (text.Length > limit - 2) throw new PayloadTooLargeException(kind, limit);
            var length = text.Length + 2;
            var plain = new Buffer(limit, kind, length);
            var target = plain.GetSpan(length);
            target[0] = target[length - 1] = (byte)'"';
            Utf8.GetBytes(text, target[1..]);
            plain.Advance(length);
            return new SerializedJson(plain, length);
        }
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

    internal sealed class Buffer(int limit, EndpointPayloadKind kind = EndpointPayloadKind.Response, int capacity = 256) : IBufferWriter<byte>, IDisposable
    {
        private byte[] bytes = ArrayPool<byte>.Shared.Rent(Math.Min(capacity, limit));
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
    private Action? receipt;
    // Native transports may acknowledge a copy before the asynchronous caller resumes.
    internal void OnDelivered(Action callback) => receipt = callback;
    internal void Delivered() => Interlocked.Exchange(ref receipt, null)?.Invoke();
    internal ReadOnlyMemory<byte> Utf8 => owner?.Written ?? throw new ObjectDisposedException(nameof(SerializedJson));
    internal int CharacterCount { get; } = characterCount;
    public void Dispose() => Interlocked.Exchange(ref owner, null)?.Dispose();
}
