using System.Buffers.Binary;
using System.IO.Compression;
using NetWiv.Desktop.Services;

// Synthetic format fixtures written from the published PNG/ICO layouts. No
// application assets, external image tools or platform encoders are involved.
internal static class ImageDecodeChecks
{
    internal static void Run(IDesktopServices services, Action<bool, string> check)
    {
        byte[] rgba = [17, 34, 51, 255, 10, 20, 30, 128, 63, 127, 191, 0, 4, 5, 6, 1];
        var scan = new byte[18];
        rgba.AsSpan(0, 8).CopyTo(scan.AsSpan(1)); rgba.AsSpan(8).CopyTo(scan.AsSpan(10));
        var png = Png(2, 2, 8, 6, scan);
        Expect(png, 2, 2, rgba, "RGBA PNG preserves row order, low alpha and transparent RGB");
        Expect(Png(2, 2, 8, 6, scan, splitData: true), 2, 2, rgba,
            "PNG reads zlib headers, data and trailer across single-byte and empty IDAT chunks");
        var interlaced = new byte[19];
        rgba.AsSpan(0, 4).CopyTo(interlaced.AsSpan(1)); rgba.AsSpan(4, 4).CopyTo(interlaced.AsSpan(6));
        rgba.AsSpan(8, 8).CopyTo(interlaced.AsSpan(11));
        Expect(Png(2, 2, 8, 6, interlaced, interlace: 1), 2, 2, rgba, "Adam7 PNG preserves exact RGBA rows");
        Expect(Png(2, 1, 8, 3, [0, 0, 1], [255, 0, 0, 0, 255, 0], [0, 128]), 2, 1,
            [255, 0, 0, 0, 0, 255, 0, 128], "indexed PNG preserves palette transparency");
        Expect(Png(1, 1, 16, 6, [0, 255, 255, 0, 0, 128, 128, 64, 64]), 1, 1,
            [255, 0, 128, 64], "16-bit RGBA PNG converts to RGBA8");
        Expect(Png(3, 1, 16, 0, [0, 0, 0, 18, 52, 255, 255]), 3, 1,
            [0, 0, 0, 255, 18, 18, 18, 255, 255, 255, 255, 255], "16-bit grayscale PNG expands to RGBA8");
        var small = Png(1, 1, 8, 6, [0, 255, 0, 0, 255]);
        Expect(Ico((1, 1, small), (2, 2, png)), 2, 2, rgba, "PNG ICO selects its largest frame");
        Expect(Ico((2, 2, png), (1, 1, small)), 2, 2, rgba, "ICO frame selection is independent of directory order");
        Expect(Ico((2, 2, Dib(2, 2, rgba, 32))), 2, 2, rgba, "BMP32 ICO preserves BGRA, straight alpha and bottom-up rows");
        Expect(Ico((2, 2, Dib(2, 2, rgba, 32)[..56])), 2, 2, rgba, "BMP32 ICO permits an absent optional AND mask");
        var masked32 = Dib(2, 2, rgba, 32); masked32[60] = 128;
        var masked32Pixels = rgba.ToArray(); masked32Pixels[3] = 0;
        Expect(Ico((2, 2, masked32)), 2, 2, masked32Pixels, "BMP32 ICO applies its AND mask even to an opaque alpha sample");
        byte[] rgb555 = [255, 0, 0, 255, 25, 58, 132, 255, 0, 255, 255, 255,
            8, 16, 25, 255, 247, 239, 230, 0, 132, 123, 115, 255];
        Expect(Ico((3, 2, Dib555(false))), 3, 2, rgb555, "BMP16 ICO expands BGR555 with rounding, padded rows and AND mask");
        Expect(Ico((3, 2, Dib555(true))), 3, 2, rgb555, "top-down BMP16 ICO preserves row and mask orientation");
        Expect(Ico((1, 1, ExtendedDib(108, 32, 0, 0xFF112233))), 1, 1, [17, 34, 51, 255], "V4 BI_RGB32 ICO preserves exact RGBA");
        Expect(Ico((1, 1, ExtendedDib(124, 32, 0, 0xFF112233))), 1, 1, [17, 34, 51, 255], "V5 BI_RGB32 ICO preserves exact RGBA");
        Expect(Ico((1, 1, ExtendedDib(40, 16, 3, (3 << 11) | (7 << 5) | 16, 0xF800, 0x7E0, 0x1F))), 1, 1,
            [25, 28, 132, 255], "INFO40 RGB565 bitfields expand to exact RGBA");
        Expect(Ico((1, 1, ExtendedDib(40, 32, 3, 0x00112233, 0xFF0000, 0xFF00, 0xFF))), 1, 1,
            [17, 34, 51, 255], "INFO40 RGB888 bitfields synthesize opaque alpha");
        Expect(Ico((1, 1, ExtendedDib(52, 16, 3, (3 << 11) | (7 << 5) | 16, 0xF800, 0x7E0, 0x1F))), 1, 1,
            [25, 28, 132, 255], "V2 RGB565 inline bitfields preserve exact RGBA");
        Expect(Ico((1, 1, ExtendedDib(56, 32, 3, 0x11223380, 0xFF000000, 0xFF0000, 0xFF00, 0xFF))), 1, 1,
            [17, 34, 51, 128], "V3 inline bitfields preserve an explicit straight alpha channel");
        var rle8 = RleDib(8, 2, 2, [2, 1, 0, 0, 2, 2, 0, 1]); rle8[^4] = 64;
        var rle8Pixels = PalettePixels(2, 2, 1, 1); rle8Pixels[7] = 0;
        Expect(Ico((2, 2, rle8)), 2, 2, rle8Pixels, "RLE8 encoded rows preserve colors, opaque alpha and AND mask");
        Expect(Ico((4, 1, RleDib(4, 4, 1, [4, 0x12, 0, 1]))), 4, 1, PalettePixels(1, 2, 1, 2), "RLE4 encoded run alternates its two palette indices");
        Expect(Ico((3, 1, RleDib(8, 3, 1, [0, 3, 1, 2, 3, 0, 0, 1]))), 3, 1, PalettePixels(1, 2, 3), "RLE8 absolute run consumes word padding");
        Expect(Ico((5, 1, RleDib(4, 5, 1, [0, 5, 0x12, 0x30, 0x10, 0, 0, 0, 0, 1]))), 5, 1,
            PalettePixels(1, 2, 3, 0, 1), "RLE4 absolute run consumes nibble and word padding before final EOL");
        Expect(Ico((4, 2, RleDib(8, 4, 2, [1, 1, 0, 2, 2, 1, 1, 2, 0, 1]))), 4, 2,
            PalettePixels(0, 0, 0, 2, 1, 0, 0, 0), "RLE delta retains opaque palette-zero pixels in skipped positions");
        var implicitRle = RleDib(8, 1, 1, [1, 0, 0, 1]); implicitRle.AsSpan(20, 4).Clear();
        Expect(Ico((1, 1, implicitRle)), 1, 1, PalettePixels(0), "RLE end marker locates the AND mask when sizeImage is zero");
        byte[] masked = [11, 22, 33, 255, 44, 55, 66, 255, 77, 88, 99, 0,
            101, 102, 103, 255, 111, 112, 113, 255, 121, 122, 123, 255];
        Expect(Ico((3, 2, Dib(3, 2, masked, 24))), 3, 2, masked,
            "BMP24 ICO handles padded rows and the one-bit transparency mask");
        Expect(Ico((1, 1, IndexedDib(8, 1, 0))), 1, 1, [42, 255, 0, 255], "BMP8 ICO supports a valid reduced palette");
        Expect(Ico((1, 1, IndexedDib(8, 256, 255))), 1, 1, [42, 0, 255, 255], "BMP8 ICO supports its full palette");
        Expect(Ico((1, 1, IndexedDib(4, 1, 0))), 1, 1, [42, 255, 0, 255], "BMP4 ICO supports a valid reduced palette");
        Expect(Ico((1, 1, IndexedDib(1, 2, 1))), 1, 1, [42, 254, 1, 255], "BMP1 ICO supports its full palette");
        Expect(Ico((3, 2, Indexed1MaskedDib())), 3, 2,
            [42, 254, 1, 255, 42, 255, 0, 255, 42, 254, 1, 0, 42, 255, 0, 0, 42, 254, 1, 255, 42, 255, 0, 255],
            "colored BMP1 ICO preserves row padding, bottom-up order and AND mask");
        var bigScan = new byte[256 * (1 + 256 * 4)];
        var bigRgba = new byte[256 * 256 * 4];
        for (var y = 0; y < 256; y++)
            for (var x = 0; x < 256; x++)
            {
                var at = (y * 256 + x) * 4;
                bigRgba[at] = (byte)x; bigRgba[at + 1] = (byte)y; bigRgba[at + 3] = 255;
                bigRgba.AsSpan(at, 4).CopyTo(bigScan.AsSpan(y * 1025 + 1 + x * 4));
            }
        Expect(Ico((1, 1, small), (256, 256, Png(256, 256, 8, 6, bigScan))), 256, 256, bigRgba,
            "ICO zero dimension bytes mean a 256-pixel frame");
        var directory = Directory.CreateTempSubdirectory("netwiv-image-fixture-");
        try
        {
            var path = Path.Combine(directory.FullName, "synthetic.ico");
            File.WriteAllBytes(path, Ico((1, 1, small), (2, 2, png)));
            Expect(File.ReadAllBytes(path), 2, 2, rgba, "encoded bytes read from an owned ICO file preserve pixels");
        }
        finally { directory.Delete(true); }

        Reject([], "empty image input fails explicitly");
        Reject([1, 2, 3], "unrecognized image input fails explicitly");
        Reject(Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=="),
            "valid GIF is rejected outside the PNG/ICO contract");
        Reject([137, 80, 78, 71, 13, 10, 26, 10, 0], "truncated PNG fails explicitly");
        Reject(Png(2, 2, 8, 6, [0, 1]), "PNG with incomplete scanlines fails explicitly");
        Reject(Png(100_000, 100_000, 8, 6, [0]), "oversized PNG fails before returning pixel storage");
        Reject([0, 0, 1, 0, 0, 0], "ICO without frames fails explicitly");
        Reject([0, 0, 1, 0, 1, 0, 1], "truncated ICO directory fails explicitly");
        var invalidOffset = Ico((1, 1, small));
        BinaryPrimitives.WriteUInt32LittleEndian(invalidOffset.AsSpan(18), uint.MaxValue);
        Reject(invalidOffset, "ICO frame offset outside its input fails explicitly");
        var invalidLength = Ico((1, 1, small));
        BinaryPrimitives.WriteUInt32LittleEndian(invalidLength.AsSpan(14), uint.MaxValue);
        Reject(invalidLength, "ICO frame length outside its input fails explicitly");
        Reject(Ico((2, 2, small)), "ICO directory and decoded frame dimensions must match");
        Reject(Ico((2, 2, new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0 })),
            "truncated selected ICO frame fails explicitly");
        Reject(Ico((2, 2, Dib(2, 2, rgba, 32)[..40])), "ICO DIB header without pixel rows fails explicitly");
        Reject(Ico((2, 2, Dib(2, 2, rgba, 32)[..44])), "ICO DIB with a partial pixel row fails explicitly");
        Reject(Ico((2, 2, Dib(2, 2, rgba, 32)[..57])), "ICO DIB with a partial AND mask fails explicitly");
        Reject(Ico((1, 1, IndexedDib(8, 1, 255))), "BMP8 ICO rejects an index outside its declared palette");
        Reject(Ico((1, 1, IndexedDib(4, 1, 15))), "BMP4 ICO rejects an index outside its declared palette");
        Reject(Ico((1, 1, IndexedDib(1, 1, 1))), "BMP1 ICO rejects an index outside its declared palette");
        Reject(Ico((1, 1, ExtendedDib(40, 16, 3, 0, 0xF800, 0x7E0, 0x7E0))), "DIB overlapping channel masks fail explicitly");
        Reject(Ico((1, 1, ExtendedDib(40, 16, 3, 0, 0x1F0000, 0x7E0, 0x1F))), "DIB channel masks outside their bit depth fail explicitly");
        Reject(Ico((1, 1, ExtendedDib(40, 16, 3, 0, 0xA800, 0x7E0, 0x1F))), "DIB noncontiguous channel masks fail explicitly");
        Reject(Ico((1, 1, ExtendedDib(40, 16, 3, 0, 0xF800, 0x7E0, 0x1F)[..48])), "DIB incomplete external channel masks fail explicitly");
        Reject(Ico((1, 1, RleDib(8, 1, 1, [1, 1], false))), "RLE without its end marker fails explicitly");
        Reject(Ico((2, 1, RleDib(8, 2, 1, [3, 1, 0, 1]))), "RLE encoded run beyond its row fails explicitly");
        Reject(Ico((3, 1, RleDib(8, 3, 1, [0, 3, 1, 2], false))), "RLE truncated absolute run fails explicitly");
        Reject(Ico((3, 1, RleDib(8, 3, 1, [0, 3, 1, 2, 3], false))), "RLE missing absolute word padding fails explicitly");
        Reject(Ico((1, 1, RleDib(8, 1, 1, [0, 2, 2, 0, 0, 1]))), "RLE delta outside the image fails explicitly");
        Reject(Ico((1, 1, RleDib(8, 1, 1, [0, 2, 0, 1, 0, 1]))), "RLE delta beyond the last row fails explicitly");
        Reject(Ico((1, 1, RleDib(4, 1, 1, [0, 0, 0, 0, 0, 1]))), "RLE excess EOL fails explicitly");
        Reject(Ico((1, 1, RleDib(8, 1, 1, [0, 0, 1, 0, 0, 1]))), "RLE run after the last row fails explicitly");
        Reject(Ico((1, 1, RleDib(8, 1, 1, [1, 255, 0, 1]))), "RLE palette index outside its declared palette fails explicitly");
        var oversizedRle = RleDib(4, 1, 1, [1, 0x10, 0, 1]);
        BinaryPrimitives.WriteUInt32LittleEndian(oversizedRle.AsSpan(20), uint.MaxValue);
        Reject(Ico((1, 1, oversizedRle)), "RLE declared extent outside its input fails explicitly");
        var topDownRle = RleDib(8, 1, 1, [1, 1, 0, 1]); BinaryPrimitives.WriteInt32LittleEndian(topDownRle.AsSpan(8), -2);
        Reject(Ico((1, 1, topDownRle)), "top-down compressed DIB fails explicitly");
        Expect(png, 2, 2, rgba, "decoder remains usable after rejected input");

        void Expect(byte[] encoded, int width, int height, byte[] expected, string label)
        {
            var actual = services.DecodeImage(encoded);
            check(actual.Width == width && actual.Height == height && actual.Stride == width * 4 && actual.Pixels.Span.SequenceEqual(expected), label);
        }
        void Reject(byte[] encoded, string label)
        {
            try { services.DecodeImage(encoded); }
            catch (Exception error) when (error is ArgumentException or InvalidDataException or NotSupportedException
                or System.Runtime.InteropServices.ExternalException or InvalidOperationException)
            { check(true, label); return; }
            throw new InvalidOperationException(label);
        }
    }

    private static byte[] Png(int width, int height, byte depth, byte color, byte[] scanlines, byte[]? palette = null, byte[]? alpha = null, byte interlace = 0, bool splitData = false)
    {
        using var result = new MemoryStream(); result.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = depth; header[9] = color; header[12] = interlace; Chunk(result, "IHDR", header);
        if (palette is not null) Chunk(result, "PLTE", palette);
        if (alpha is not null) Chunk(result, "tRNS", alpha);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, true)) zlib.Write(scanlines);
        if (splitData)
        {
            Chunk(result, "IDAT", []);
            foreach (var value in compressed.ToArray()) { Chunk(result, "IDAT", [value]); Chunk(result, "IDAT", []); }
        }
        else Chunk(result, "IDAT", compressed.ToArray());
        Chunk(result, "IEND", []);
        return result.ToArray();
    }
    private static void Chunk(Stream target, string kind, byte[] data)
    {
        Span<byte> length = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(length, data.Length); target.Write(length);
        var type = System.Text.Encoding.ASCII.GetBytes(kind); target.Write(type); target.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (var value in type.Concat(data))
        { crc ^= value; for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0); }
        BinaryPrimitives.WriteUInt32BigEndian(length, ~crc); target.Write(length);
    }
    private static byte[] Ico(params (int Width, int Height, byte[] Bytes)[] frames)
    {
        var result = new byte[checked(6 + frames.Length * 16 + frames.Sum(frame => frame.Bytes.Length))];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2), 1); BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(4), checked((ushort)frames.Length));
        var offset = 6 + frames.Length * 16;
        for (var i = 0; i < frames.Length; i++)
        {
            var entry = result.AsSpan(6 + i * 16, 16); var frame = frames[i];
            entry[0] = (byte)(frame.Width == 256 ? 0 : frame.Width); entry[1] = (byte)(frame.Height == 256 ? 0 : frame.Height);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[6..], frame.Bytes[0] == 137 ? (ushort)32 : BinaryPrimitives.ReadUInt16LittleEndian(frame.Bytes.AsSpan(14)));
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], frame.Bytes.Length); BinaryPrimitives.WriteInt32LittleEndian(entry[12..], offset);
            frame.Bytes.CopyTo(result, offset); offset += frame.Bytes.Length;
        }
        return result;
    }
    private static byte[] Dib(int width, int height, byte[] rgba, int bits)
    {
        var stride = ((width * bits + 31) / 32) * 4; var maskStride = ((width + 31) / 32) * 4;
        var result = new byte[40 + height * (stride + maskStride)];
        BinaryPrimitives.WriteInt32LittleEndian(result, 40); BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), height * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12), 1); BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14), (ushort)bits);
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++)
        {
            var at = (y * width + x) * 4; var target = 40 + (height - y - 1) * stride + x * (bits / 8);
            result[target] = rgba[at + 2]; result[target + 1] = rgba[at + 1]; result[target + 2] = rgba[at];
            if (bits == 32) result[target + 3] = rgba[at + 3];
            if (rgba[at + 3] == 0) result[40 + height * stride + (height - y - 1) * maskStride + x / 8] |= (byte)(128 >> (x % 8));
        }
        return result;
    }
    private static byte[] IndexedDib(int bits, int colors, int index)
    {
        var result = new byte[40 + colors * 4 + 8];
        BinaryPrimitives.WriteInt32LittleEndian(result, 40); BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12), 1); BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14), (ushort)bits);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(32), colors);
        for (var i = 0; i < colors; i++) { result[40 + i * 4] = (byte)i; result[41 + i * 4] = (byte)(255 - i); result[42 + i * 4] = 42; }
        result[40 + colors * 4] = (byte)(index << (8 - bits));
        return result;
    }
    private static byte[] Indexed1MaskedDib()
    {
        var result = new byte[64];
        IndexedDib(1, 2, 0).AsSpan(0, 48).CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), 3); BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), 4);
        result.AsSpan(48, 8).Fill(255); result[48] = 0x5F; result[52] = 0xBF;
        result[56] = 0x80; result[60] = 0x20;
        return result;
    }
    private static byte[] Dib555(bool topDown)
    {
        var result = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(result, 40); BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), topDown ? -4 : 4);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12), 1); BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14), 16);
        ushort[] values = [(31 << 10), (3 << 10) | (7 << 5) | 16, (31 << 5) | 31,
            (1 << 10) | (2 << 5) | 3, (30 << 10) | (29 << 5) | 28, (16 << 10) | (15 << 5) | 14];
        for (var y = 0; y < 2; y++) for (var x = 0; x < 3; x++)
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(40 + (topDown ? y : 1 - y) * 8 + x * 2), values[y * 3 + x]);
        result[56 + (topDown ? 1 : 0) * 4] = 64;
        return result;
    }
    private static byte[] ExtendedDib(int header, int bits, uint compression, uint pixel, uint red = 0, uint green = 0, uint blue = 0, uint alpha = 0)
    {
        var start = header + (header == 40 && compression == 3 ? 12 : 0);
        var result = new byte[start + 8];
        BinaryPrimitives.WriteInt32LittleEndian(result, header); BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12), 1); BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14), (ushort)bits);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(16), compression);
        if (compression == 3)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(40), red); BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(44), green);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(48), blue);
            if (header >= 56) BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(52), alpha);
        }
        if (bits == 16) BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(start), (ushort)pixel);
        else BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(start), pixel);
        return result;
    }
    private static byte[] RleDib(int bits, int width, int height, byte[] commands, bool mask = true)
    {
        var result = new byte[56 + commands.Length + (mask ? ((width + 31) / 32) * 4 * height : 0)];
        BinaryPrimitives.WriteInt32LittleEndian(result, 40); BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8), height * 2);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(12), 1); BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(14), (ushort)bits);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(16), bits == 8 ? 1 : 2);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(20), commands.Length); BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(32), 4);
        byte[] palette = [51, 34, 17, 0, 90, 80, 70, 0, 120, 110, 100, 0, 150, 140, 130, 0];
        palette.CopyTo(result, 40); commands.CopyTo(result, 56);
        return result;
    }
    private static byte[] PalettePixels(params byte[] indices)
    {
        byte[] palette = [17, 34, 51, 255, 70, 80, 90, 255, 100, 110, 120, 255, 130, 140, 150, 255];
        var result = new byte[indices.Length * 4];
        for (var i = 0; i < indices.Length; i++) palette.AsSpan(indices[i] * 4, 4).CopyTo(result.AsSpan(i * 4));
        return result;
    }
}
