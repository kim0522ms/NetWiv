using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Services;

public sealed unsafe partial class WindowsDesktopServices
{
    public PixelBuffer DecodeImage(ReadOnlySpan<byte> encoded) => WindowsImages.Decode(encoded);
}

internal static unsafe partial class WindowsImages
{
    internal static PixelBuffer Decode(ReadOnlySpan<byte> encoded)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var png = encoded.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ico = encoded.StartsWith(new byte[] { 0, 0, 1, 0 });
        if (!png && !ico) throw new NotSupportedException("Only PNG and ICO image decoding is supported.");
        if (ico)
        {
            var selected = IconImageDecoder.Select(encoded);
            var payload = encoded.Slice(selected.Offset, selected.Length);
            if (!payload.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                return IconImageDecoder.DecodeDib(payload, selected.Width, selected.Height);
            var image = Decode(payload);
            if (image.Width != selected.Width || image.Height != selected.Height)
                throw new InvalidDataException("The ICO frame dimensions do not match its directory.");
            return image;
        }
        PngImageValidator.Validate(encoded);
        var initialization = CoInitializeEx(0, 0);
        var initialized = initialization >= 0;
        if (!initialized && initialization != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(initialization);
        nint stream = 0;
        IWicFactory? factory = null;
        IWicDecoder? decoder = null;
        IWicFrame? frame = null;
        IWicConverter? converter = null;
        try
        {
            var clsid = new Guid("CACAF262-9370-4615-A13B-9F5539DA4C0A");
            var iid = new Guid("EC5EC8A9-C395-4314-9C77-54D7A935FF70");
            Marshal.ThrowExceptionForHR(CoCreateInstance(in clsid, 0, 1, in iid, out factory));
            fixed (byte* bytes = encoded) stream = SHCreateMemStream(bytes, (uint)encoded.Length);
            if (stream == 0) throw new OutOfMemoryException("Image stream could not be allocated.");
            Marshal.ThrowExceptionForHR(factory.CreateDecoderFromStream(stream, 0, 0, out decoder));
            Marshal.ThrowExceptionForHR(decoder.GetFrameCount(out var count));
            if (count == 0) throw new InvalidDataException("The image contains no frames.");
            Marshal.ThrowExceptionForHR(decoder.GetFrame(0, out frame));
            Marshal.ThrowExceptionForHR(frame.GetSize(out var pixelWidth, out var pixelHeight));
            if (pixelWidth == 0 || pixelHeight == 0 || (ulong)pixelWidth * pixelHeight > 64UL * 1024 * 1024)
                throw new InvalidDataException("Decoded image exceeds the 64-megapixel limit.");
            Marshal.ThrowExceptionForHR(factory.CreateFormatConverter(out converter));
            var rgba = new Guid("F5C7AD2D-6A8D-43DD-A7A8-A29935261AE9");
            Marshal.ThrowExceptionForHR(converter.Initialize(frame, in rgba, 0, 0, 0, 0));
            var stride = checked(pixelWidth * 4);
            var pixels = new byte[checked((int)(stride * pixelHeight))];
            fixed (byte* bytes = pixels) Marshal.ThrowExceptionForHR(converter.CopyPixels(0, stride, (uint)pixels.Length, (nint)bytes));
            return new PixelBuffer(checked((int)pixelWidth), checked((int)pixelHeight), pixels);
        }
        finally
        {
            Release(converter); Release(frame); Release(decoder); Release(factory);
            if (stream != 0) Marshal.Release(stream);
            if (initialized) CoUninitialize();
        }
    }

    internal static nint CreateIcon(PixelBuffer image)
    {
        var color = CreateBitmap(image, true);
        nint mask = 0;
        try
        {
            var maskBytes = new byte[checked(((image.Width + 15) / 16) * 2 * image.Height)];
            fixed (byte* pixels = maskBytes) mask = CreateBitmap(image.Width, image.Height, 1, 1, pixels);
            if (mask == 0) throw WindowsMenuDriver.LastError("CreateBitmap");
            var info = new IconInfo { IsIcon = 1, Color = color, Mask = mask };
            var icon = CreateIconIndirect(ref info);
            if (icon == 0) throw WindowsMenuDriver.LastError("CreateIconIndirect");
            return icon;
        }
        finally { if (mask != 0) DeleteObject(mask); DeleteObject(color); }
    }

    internal static nint CreateBitmap(PixelBuffer image, bool premultiply)
    {
        var header = new BitmapHeader { Size = 40, Width = image.Width, Height = -image.Height, Planes = 1, Bits = 32 };
        var bitmap = CreateDIBSection(0, ref header, 0, out var destination, 0, 0);
        if (bitmap == 0) throw WindowsMenuDriver.LastError("CreateDIBSection");
        var source = image.Pixels.Span;
        var target = new Span<byte>((void*)destination, source.Length);
        for (var i = 0; i < source.Length; i += 4)
        {
            var alpha = source[i + 3];
            target[i] = premultiply ? (byte)((source[i + 2] * alpha + 127) / 255) : source[i + 2];
            target[i + 1] = premultiply ? (byte)((source[i + 1] * alpha + 127) / 255) : source[i + 1];
            target[i + 2] = premultiply ? (byte)((source[i] * alpha + 127) / 255) : source[i];
            target[i + 3] = alpha;
        }
        return bitmap;
    }
    internal static void ReleaseBitmap(nint bitmap) { if (bitmap != 0) DeleteObject(bitmap); }
    private static void Release(object? value) => WindowsComOwnership.Release(value);
    [StructLayout(LayoutKind.Sequential)] private struct BitmapHeader
    { public uint Size; public int Width; public int Height; public ushort Planes; public ushort Bits; public uint Compression; public uint ImageSize; public int X; public int Y; public uint Used; public uint Important; }
    [StructLayout(LayoutKind.Sequential)] private struct IconInfo { public int IsIcon; public uint X; public uint Y; public nint Mask; public nint Color; }
    [LibraryImport("ole32")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32")] private static partial void CoUninitialize();
    [LibraryImport("ole32")] private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IWicFactory>))] out IWicFactory factory);
    [LibraryImport("shlwapi")] private static partial nint SHCreateMemStream(byte* bytes, uint size);
    [LibraryImport("gdi32", SetLastError = true)] private static partial nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint pixels, nint section, uint offset);
    [LibraryImport("gdi32", SetLastError = true)] private static partial nint CreateBitmap(int width, int height, uint planes, uint bits, byte* pixels);
    [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(nint bitmap);
    [LibraryImport("user32", SetLastError = true)] private static partial nint CreateIconIndirect(ref IconInfo info);
}

// Only the method prefixes used here are projected. Their slot order follows wincodec.h.
[GeneratedComInterface, Guid("EC5EC8A9-C395-4314-9C77-54D7A935FF70")]
internal partial interface IWicFactory
{
    [PreserveSig] int CreateDecoderFromFilename(nint file, nint vendor, uint access, uint cache, out nint decoder);
    [PreserveSig] int CreateDecoderFromStream(nint stream, nint vendor, uint cache, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IWicDecoder>))] out IWicDecoder decoder);
    [PreserveSig] int CreateDecoderFromFileHandle(nuint file, nint vendor, uint cache, out nint decoder);
    [PreserveSig] int CreateComponentInfo(in Guid clsid, out nint info);
    [PreserveSig] int CreateDecoder(in Guid format, nint vendor, out nint decoder);
    [PreserveSig] int CreateEncoder(in Guid format, nint vendor, out nint encoder);
    [PreserveSig] int CreatePalette(out nint palette);
    [PreserveSig] int CreateFormatConverter([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IWicConverter>))] out IWicConverter converter);
}
[GeneratedComInterface, Guid("9EDDE9E7-8DEE-47EA-99DF-E6FAF2ED44BF")]
internal partial interface IWicDecoder
{
    [PreserveSig] int QueryCapability(nint stream, out uint capability);
    [PreserveSig] int Initialize(nint stream, uint cache);
    [PreserveSig] int GetContainerFormat(out Guid format);
    [PreserveSig] int GetDecoderInfo(out nint info);
    [PreserveSig] int CopyPalette(nint palette);
    [PreserveSig] int GetMetadataQueryReader(out nint reader);
    [PreserveSig] int GetPreview(out nint preview);
    [PreserveSig] int GetColorContexts(uint count, nint contexts, out uint actual);
    [PreserveSig] int GetThumbnail(out nint thumbnail);
    [PreserveSig] int GetFrameCount(out uint count);
    [PreserveSig] int GetFrame(uint index, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IWicFrame>))] out IWicFrame frame);
}
[GeneratedComInterface, Guid("00000120-A8F2-4877-BA0A-FD2B6645FB94")]
internal partial interface IWicSource
{
    [PreserveSig] int GetSize(out uint width, out uint height);
    [PreserveSig] int GetPixelFormat(out Guid format);
    [PreserveSig] int GetResolution(out double x, out double y);
    [PreserveSig] int CopyPalette(nint palette);
    [PreserveSig] int CopyPixels(nint rectangle, uint stride, uint size, nint pixels);
}
[GeneratedComInterface, Guid("3B16811B-6A43-4EC9-A813-3D930C13B940")]
internal partial interface IWicFrame : IWicSource { }
[GeneratedComInterface, Guid("00000301-A8F2-4877-BA0A-FD2B6645FB94")]
internal partial interface IWicConverter : IWicSource
{
    [PreserveSig] int Initialize(IWicSource source, in Guid format, uint dither, nint palette, double alpha, uint paletteType);
    [PreserveSig] int CanConvert(in Guid source, in Guid destination, out int canConvert);
}
