using System.Buffers.Binary;

namespace NetWiv.Desktop.Services;

internal static class WindowsDibPixels
{
    internal static byte[] Encode(PixelBuffer image)
    {
        var bytes = new byte[checked(124 + image.Pixels.Length)];
        void U32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);
        U32(0, 124);
        U32(4, (uint)image.Width);
        U32(8, unchecked((uint)-image.Height));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14), 32);
        U32(16, 3);
        U32(20, (uint)image.Pixels.Length);
        U32(40, 0x00FF0000); U32(44, 0x0000FF00); U32(48, 0x000000FF); U32(52, 0xFF000000);
        U32(56, 0x73524742); U32(108, 4);
        var source = image.Pixels.Span;
        for (var i = 0; i < source.Length; i += 4)
        {
            bytes[124 + i] = source[i + 2]; bytes[125 + i] = source[i + 1];
            bytes[126 + i] = source[i]; bytes[127 + i] = source[i + 3];
        }
        return bytes;
    }

    internal static PixelBuffer Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 40) throw new InvalidDataException("DIB header is truncated.");
        var header = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (header is not (40 or 52 or 56 or 108 or 124) || header > bytes.Length) throw new NotSupportedException("Unsupported DIB header.");
        var width = BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]);
        var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]);
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(bytes[12..]);
        var bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes[14..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]);
        if (width <= 0 || signedHeight is 0 or int.MinValue || planes != 1) throw new InvalidDataException("Invalid DIB dimensions.");
        if (bits is not (24 or 32) || compression is not (0 or 3)) throw new NotSupportedException("Only uncompressed 24/32-bit DIB images are supported.");
        if (compression == 3 && bits != 32) throw new NotSupportedException("Only 32-bit bitfield DIB images are supported.");
        var height = Math.Abs(signedHeight);
        var stride = checked((int)((checked((long)width * bits) + 31) / 32 * 4));
        var pixelOffset = checked((int)header);
        uint red = 0x00FF0000, green = 0x0000FF00, blue = 0x000000FF, alpha = 0;
        if (compression == 3)
        {
            if (bytes.Length < 52) throw new InvalidDataException("DIB bitfields are truncated.");
            red = BinaryPrimitives.ReadUInt32LittleEndian(bytes[40..]);
            green = BinaryPrimitives.ReadUInt32LittleEndian(bytes[44..]);
            blue = BinaryPrimitives.ReadUInt32LittleEndian(bytes[48..]);
            if (header >= 56) alpha = BinaryPrimitives.ReadUInt32LittleEndian(bytes[52..]);
            else if (header == 40) pixelOffset = checked(pixelOffset + 12);
            if (red != 0x00FF0000 || green != 0x0000FF00 || blue != 0x000000FF || alpha is not (0 or 0xFF000000))
                throw new NotSupportedException("This DIB uses unsupported channel masks.");
        }
        pixelOffset = checked(pixelOffset + checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes[32..]) * 4));
        var length = checked(stride * height);
        if (pixelOffset > bytes.Length || length > bytes.Length - pixelOffset) throw new InvalidDataException("DIB pixels are truncated.");
        var rgba = new byte[checked(checked(width * height) * 4)];
        for (var y = 0; y < height; y++)
        {
            var row = pixelOffset + (signedHeight < 0 ? y : height - y - 1) * stride;
            for (var x = 0; x < width; x++)
            {
                var from = row + x * (bits / 8);
                var to = (y * width + x) * 4;
                rgba[to] = bytes[from + 2]; rgba[to + 1] = bytes[from + 1]; rgba[to + 2] = bytes[from];
                rgba[to + 3] = alpha == 0 ? (byte)255 : bytes[from + 3];
            }
        }
        return new PixelBuffer(width, height, rgba);
    }
}
