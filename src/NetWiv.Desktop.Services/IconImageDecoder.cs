using System.Buffers.Binary;
using System.Numerics;

namespace NetWiv.Desktop.Services;

internal static class IconImageDecoder
{
    internal readonly record struct IconFrame(int Offset, int Length, int Width, int Height);

    internal static IconFrame Select(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length < 6 || !encoded[..4].SequenceEqual(new byte[] { 0, 0, 1, 0 }))
            throw new InvalidDataException("The ICO directory is incomplete or invalid.");
        var count = BinaryPrimitives.ReadUInt16LittleEndian(encoded[4..]);
        var directoryLength = 6 + count * 16;
        if (count == 0 || directoryLength > encoded.Length) throw new InvalidDataException("The ICO directory contains no complete frames.");
        var selected = -1; var area = 0; var depth = 0;
        for (var index = 0; index < count; index++)
        {
            var entry = encoded.Slice(6 + index * 16, 16);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (length == 0 || offset < directoryLength || offset > (uint)encoded.Length || length > (uint)encoded.Length - offset)
                throw new InvalidDataException("An ICO frame lies outside its encoded input.");
            var candidate = (entry[0] == 0 ? 256 : entry[0]) * (entry[1] == 0 ? 256 : entry[1]);
            var bits = BinaryPrimitives.ReadUInt16LittleEndian(entry[6..]);
            if (candidate > area || (candidate == area && bits > depth))
            { selected = index; area = candidate; depth = bits; }
        }
        var chosen = encoded.Slice(6 + selected * 16, 16);
        return new((int)BinaryPrimitives.ReadUInt32LittleEndian(chosen[12..]), (int)BinaryPrimitives.ReadUInt32LittleEndian(chosen[8..]),
            chosen[0] == 0 ? 256 : chosen[0], chosen[1] == 0 ? 256 : chosen[1]);
    }

    internal static PixelBuffer DecodeDib(ReadOnlySpan<byte> payload, int width, int height)
    {
        if (width is < 1 or > 256 || height is < 1 or > 256) throw new InvalidDataException("ICO dimensions must be between 1 and 256 pixels.");
        if (payload.Length < 40) throw new InvalidDataException("The ICO DIB header is incomplete.");
        var header = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        if (header is not (40 or 52 or 56 or 108 or 124)) throw new NotSupportedException("The ICO DIB header is unsupported.");
        if (header > payload.Length) throw new InvalidDataException("The ICO DIB header is incomplete.");
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(payload[16..]);
        if (compression is not (0 or 1 or 2 or 3)) throw new NotSupportedException("The ICO DIB compression is unsupported.");
        var storedHeight = BinaryPrimitives.ReadInt32LittleEndian(payload[8..]);
        if (BinaryPrimitives.ReadInt32LittleEndian(payload[4..]) != width ||
            (storedHeight != height * 2 && storedHeight != -height * 2) || BinaryPrimitives.ReadUInt16LittleEndian(payload[12..]) != 1)
            throw new InvalidDataException("ICO DIB dimensions or planes are invalid.");
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(payload[14..]);
        if (bits is not (1 or 4 or 8 or 16 or 24 or 32) || (compression == 3 && bits is not (16 or 32)) ||
            (compression == 1 && bits != 8) || (compression == 2 && bits != 4))
            throw new NotSupportedException("The ICO DIB bit depth is unsupported.");
        var colors = BinaryPrimitives.ReadUInt32LittleEndian(payload[32..]);
        var maximumColors = bits <= 8 ? 1u << bits : 256u;
        if (colors > maximumColors) throw new InvalidDataException("The ICO DIB palette is invalid.");
        if (colors == 0 && bits <= 8) colors = maximumColors;
        var maskBytes = compression == 3 && header == 40 ? 12 : 0;
        var paletteStart = (int)header + maskBytes;
        if (paletteStart > payload.Length) throw new InvalidDataException("The ICO DIB channel masks are incomplete.");
        uint red = bits == 16 ? 0x7C00u : 0xFF0000u, green = bits == 16 ? 0x3E0u : 0xFF00u;
        uint blue = bits == 16 ? 0x1Fu : 0xFFu, alpha = bits == 32 ? 0xFF000000u : 0;
        if (compression == 3)
        {
            red = BinaryPrimitives.ReadUInt32LittleEndian(payload[40..]); green = BinaryPrimitives.ReadUInt32LittleEndian(payload[44..]);
            blue = BinaryPrimitives.ReadUInt32LittleEndian(payload[48..]); alpha = header >= 56 ? BinaryPrimitives.ReadUInt32LittleEndian(payload[52..]) : 0;
            ValidateMasks(red, green, blue, alpha, bits);
        }
        var stride = ((width * bits + 31) / 32) * 4;
        var start = paletteStart + (int)colors * 4;
        if (start > payload.Length) throw new InvalidDataException("The ICO DIB palette is incomplete.");
        var pixelEnd = start + stride * height;
        byte[]? indices = null;
        if (compression is 1 or 2)
        {
            if (storedHeight < 0) throw new InvalidDataException("Compressed ICO DIB rows must be bottom-up.");
            var length = BinaryPrimitives.ReadUInt32LittleEndian(payload[20..]);
            if (length > payload.Length - start) throw new InvalidDataException("The ICO RLE stream lies outside its input.");
            indices = DecodeRle(payload.Slice(start, length == 0 ? payload.Length - start : (int)length), width, height, bits, colors, out var consumed);
            pixelEnd = start + (length == 0 ? consumed : (int)length);
        }
        var maskStride = ((width + 31) / 32) * 4;
        var maskLength = maskStride * height;
        if (payload.Length < pixelEnd || (payload.Length > pixelEnd && payload.Length - pixelEnd < maskLength))
            throw new InvalidDataException("The ICO DIB pixel rows or transparency mask are incomplete.");
        var standardBgra = bits == 32 && red == 0xFF0000 && green == 0xFF00 && blue == 0xFF && alpha is 0 or 0xFF000000;
        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++)
        {
            var row = storedHeight < 0 ? y : height - y - 1;
            var at = start + row * stride + x * bits / 8;
            var target = rgba.AsSpan((y * width + x) * 4, 4);
            target[3] = 255;
            if (standardBgra)
            {
                target[0] = payload[at + 2]; target[1] = payload[at + 1]; target[2] = payload[at];
                target[3] = alpha == 0 ? (byte)255 : payload[at + 3];
            }
            else if (bits <= 8)
            {
                var index = indices is null ? (payload[at] >> (8 - bits - x * bits % 8)) & ((1 << bits) - 1) : indices[row * width + x];
                if (index >= colors) throw new InvalidDataException("An ICO DIB pixel references an absent palette entry.");
                var color = payload.Slice(paletteStart + index * 4, 3);
                target[0] = color[2]; target[1] = color[1]; target[2] = color[0];
            }
            else if (bits == 24)
            { target[0] = payload[at + 2]; target[1] = payload[at + 1]; target[2] = payload[at]; }
            else
            {
                var value = bits == 16 ? BinaryPrimitives.ReadUInt16LittleEndian(payload[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(payload[at..]);
                target[0] = Sample(value, red, 0); target[1] = Sample(value, green, 0); target[2] = Sample(value, blue, 0);
                target[3] = Sample(value, alpha, 255);
            }
            if (payload.Length > pixelEnd && (payload[pixelEnd + row * maskStride + x / 8] & (128 >> (x % 8))) != 0) target[3] = 0;
        }
        return PixelBuffer.TakeOwnership(width, height, rgba);
    }

    private static byte[] DecodeRle(ReadOnlySpan<byte> data, int width, int height, int bits, uint colors, out int consumed)
    {
        var indices = new byte[width * height];
        var position = 0; var x = 0; var y = 0;
        while (true)
        {
            var count = RleByte(data, ref position); var value = RleByte(data, ref position);
            if (count != 0)
            {
                CheckRun(count);
                for (var i = 0; i < count; i++) Store(bits == 8 ? value : (value >> (i % 2 == 0 ? 4 : 0)) & 15);
            }
            else if (value == 0)
            {
                x = 0;
                if (++y > height) throw new InvalidDataException("An ICO RLE row lies outside the image.");
            }
            else if (value == 1) { consumed = position; return indices; }
            else if (value == 2)
            {
                var dx = RleByte(data, ref position); var dy = RleByte(data, ref position);
                if (x + dx > width || y + dy >= height) throw new InvalidDataException("An ICO RLE delta lies outside the image.");
                x += dx; y += dy;
            }
            else
            {
                CheckRun(value);
                var bytes = (value * bits + 7) / 8;
                if (bytes > data.Length - position) throw new InvalidDataException("The ICO RLE absolute run is incomplete.");
                for (var i = 0; i < value; i++)
                {
                    var packed = data[position + i * bits / 8];
                    Store(bits == 8 ? packed : (packed >> (i % 2 == 0 ? 4 : 0)) & 15);
                }
                position += bytes;
                if ((bytes & 1) != 0) RleByte(data, ref position);
            }
        }
        void CheckRun(int count)
        {
            if (y >= height || count > width - x) throw new InvalidDataException("An ICO RLE run lies outside the image.");
        }
        void Store(int index)
        {
            if (index >= colors) throw new InvalidDataException("An ICO RLE pixel references an absent palette entry.");
            indices[y * width + x++] = (byte)index;
        }
    }
    private static byte RleByte(ReadOnlySpan<byte> data, ref int position)
    {
        if (position >= data.Length) throw new InvalidDataException("The ICO RLE stream is incomplete or missing its end marker.");
        return data[position++];
    }

    private static void ValidateMasks(uint red, uint green, uint blue, uint alpha, int bits)
    {
        if (red == 0 || green == 0 || blue == 0) throw new InvalidDataException("ICO DIB RGB masks must be nonzero.");
        uint used = 0;
        foreach (var mask in new[] { red, green, blue, alpha })
        {
            if (mask == 0) continue;
            var sample = mask >> BitOperations.TrailingZeroCount(mask);
            if (((ulong)mask >> bits) != 0 || (used & mask) != 0 || ((ulong)sample & ((ulong)sample + 1)) != 0)
                throw new InvalidDataException("ICO DIB channel masks must be contiguous, disjoint and fit their bit depth.");
            used |= mask;
        }
    }
    private static byte Sample(uint value, uint mask, byte absent)
    {
        if (mask == 0) return absent;
        var shift = BitOperations.TrailingZeroCount(mask); var maximum = mask >> shift;
        return (byte)(((ulong)((value & mask) >> shift) * 255 + maximum / 2) / maximum);
    }
}
