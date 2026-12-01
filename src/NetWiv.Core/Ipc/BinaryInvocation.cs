using System.Buffers.Binary;
using System.Text.Json;

namespace NetWiv;

internal static class BinaryInvocation
{
    internal const string ContentType = "application/x-netwiv-binary";

    // Version 1: four little-endian bytes containing the UTF-8 JSON metadata length,
    // followed by that JSON object and the uninterpreted binary body.
    internal static (JsonElement Arguments, InvokeBody Body) Decode(ReadOnlyMemory<byte> frame)
    {
        if (frame.Length < 4) throw new InvokeException("Invalid binary invocation frame.");
        var length = BinaryPrimitives.ReadUInt32LittleEndian(frame.Span);
        if (length > frame.Length - 4) throw new InvokeException("Invalid binary invocation metadata length.");
        using var json = JsonDocument.Parse(frame.Slice(4, (int)length));
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvokeException("Binary invocation arguments must be an object.");
        return (json.RootElement.Clone(), InvokeBody.FromBytes(frame.Span[(4 + (int)length)..]));
    }
}
