using System.Buffers.Binary;
using NetWiv.Toolchain;

internal static class MacImageTests
{
    internal static int Run(string directory)
    {
        var file = Path.Combine(directory, "image fixture");
        Check([0xca, 0xfe, 0xba, 0xbe], false);
        Check([0xca, 0xfe, 0xba, 0xbe, 0, 0, 0, 61, 0, 1], false); // Java class header, not a fat image.
        foreach (var wide in new[] { false, true })
        foreach (var little in new[] { false, true })
        {
            var image = Thin(wide, little);
            Check(image, true);
            Check(image[..31], false);
            Put32(image.AsSpan(12), 1, little); Check(image, false); // MH_OBJECT is build data.
            Put32(image.AsSpan(12), 10, little); Check(image, false); // MH_DSYM is debug data.
            Put32(image.AsSpan(12), 6, little); Check(image, true);
            Put32(image.AsSpan(20), uint.MaxValue, little); Check(image, false);
            image = Thin(wide, little);
            Put32(image.AsSpan(4), 0, little); Check(image, false);
        }
        foreach (var wide in new[] { false, true })
        foreach (var little in new[] { false, true })
        {
            var image = Fat(wide, little);
            Check(image, true);
            Check(image[..40], false);
            Put32(image.AsSpan(4), 65, little); Check(image, false);
            image = Fat(wide, little);
            Put32(image.AsSpan(8), 7, little); Check(image, false); // Record/header CPU mismatch.
            image = Fat(wide, little);
            Put32(image.AsSpan(wide ? 32 : 24), 63, little); Check(image, false);
            image = Fat(wide, little);
            if (wide) Put64(image.AsSpan(16), ulong.MaxValue, little);
            else Put32(image.AsSpan(16), uint.MaxValue, little);
            Check(image, false);
            image = Fat(wide, little);
            if (wide) { Put32(image.AsSpan(36), 1, little); Check(image, false); }
            image = Fat(wide, little);
            if (wide) Put64(image.AsSpan(16), 8, little);
            else Put32(image.AsSpan(16), 8, little);
            Check(image, false);
        }
        var overlapping = Fat(false, false);
        Put32(overlapping.AsSpan(4), 2, false);
        overlapping.AsSpan(8, 20).CopyTo(overlapping.AsSpan(28, 20));
        Put32(overlapping.AsSpan(32), 1, false);
        Check(overlapping, false);
        Console.WriteLine("PASS: bounded Mach-O image classification rejects Java, object/debug data and invalid fat records");
        return 1;

        void Check(byte[] bytes, bool expected)
        {
            File.WriteAllBytes(file, bytes);
            if (DesktopBundler.IsMachO(file) != expected) throw new InvalidOperationException("Mach-O classification assertion failed.");
        }
    }

    private static byte[] Thin(bool wide, bool little)
    {
        var header = wide ? 32 : 28;
        var command = wide ? 72 : 56;
        var image = new byte[header + command];
        Put32(image, wide ? 0xfeedfacfu : 0xfeedfaceu, little);
        Put32(image.AsSpan(4), wide ? 0x0100000cu : 7u, little);
        Put32(image.AsSpan(12), 2, little);
        Put32(image.AsSpan(16), 1, little);
        Put32(image.AsSpan(20), (uint)command, little);
        Put32(image.AsSpan(header), wide ? 0x19u : 1u, little);
        Put32(image.AsSpan(header + 4), (uint)command, little);
        return image;
    }

    private static byte[] Fat(bool wide, bool little)
    {
        var inner = Thin(true, true);
        var image = new byte[64 + inner.Length];
        Put32(image, wide ? 0xcafebabfu : 0xcafebabeu, little);
        Put32(image.AsSpan(4), 1, little);
        Put32(image.AsSpan(8), 0x0100000c, little);
        if (wide) { Put64(image.AsSpan(16), 64, little); Put64(image.AsSpan(24), (ulong)inner.Length, little); }
        else { Put32(image.AsSpan(16), 64, little); Put32(image.AsSpan(20), (uint)inner.Length, little); }
        inner.CopyTo(image, 64);
        return image;
    }

    private static void Put32(Span<byte> bytes, uint value, bool little)
    { if (little) BinaryPrimitives.WriteUInt32LittleEndian(bytes, value); else BinaryPrimitives.WriteUInt32BigEndian(bytes, value); }
    private static void Put64(Span<byte> bytes, ulong value, bool little)
    { if (little) BinaryPrimitives.WriteUInt64LittleEndian(bytes, value); else BinaryPrimitives.WriteUInt64BigEndian(bytes, value); }
}
