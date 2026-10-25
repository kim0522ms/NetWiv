using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    public PixelBuffer DecodeImage(ReadOnlySpan<byte> encoded)
    {
        VerifyAccess();
        var png = encoded.Length >= 8 && encoded[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ico = encoded.Length >= 4 && encoded[..4].SequenceEqual(new byte[] { 0, 0, 1, 0 });
        if (!png && !ico) throw new InvalidDataException("Only PNG and ICO encoded images are supported.");
        if (png) return DecodePng(encoded);
        var frame = IconImageDecoder.Select(encoded);
        encoded = encoded.Slice(frame.Offset, frame.Length);
        // GdkPixbuf's progressive PNG loader can accept incomplete scanlines.
        // libpng's complete-image API requires the actual rows before success.
        if (encoded.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            var pixels = DecodePng(encoded);
            if (pixels.Width != frame.Width || pixels.Height != frame.Height)
                throw new InvalidDataException("ICO frame dimensions do not match its directory.");
            return pixels;
        }
        return IconImageDecoder.DecodeDib(encoded, frame.Width, frame.Height);
    }
    private static unsafe PixelBuffer DecodePng(ReadOnlySpan<byte> encoded)
    {
        var image = new LinuxImageNative.PngImage { Version = 1 };
        fixed (byte* input = encoded)
        {
            try
            {
                if (LinuxImageNative.png_image_begin_read_from_memory(ref image, input, (nuint)encoded.Length) == 0)
                    throw new InvalidDataException("The PNG header could not be decoded.");
                if (image.Width == 0 || image.Height == 0 || (ulong)image.Width * image.Height > 64UL * 1024 * 1024)
                    throw new InvalidDataException("Decoded images must fit within 256 MiB of RGBA pixels.");
                image.Format = 3; // PNG_FORMAT_RGBA: unassociated, eight-bit channels.
                image.Flags |= 4; // PNG_IMAGE_FLAG_16BIT_sRGB: untagged 16-bit samples are sRGB.
                var pixels = new byte[checked((int)((ulong)image.Width * image.Height * 4))];
                fixed (byte* output = pixels)
                    if (LinuxImageNative.png_image_finish_read(ref image, 0, output, 0, 0) == 0)
                        throw new InvalidDataException("The PNG pixel data is incomplete or invalid.");
                return new PixelBuffer((int)image.Width, (int)image.Height, pixels);
            }
            finally { LinuxImageNative.png_image_free(ref image); }
        }
    }
    public AppDirectories GetDirectories(string applicationId)
    {
        VerifyAlive();
        if (string.IsNullOrWhiteSpace(applicationId) || applicationId is "." or ".." || applicationId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("An application identity must contain ASCII letters, digits, dots, hyphens or underscores.", nameof(applicationId));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Base(string variable, string fallback) => Environment.GetEnvironmentVariable(variable) is { } path && Path.IsPathFullyQualified(path) ? path : Path.Combine(home, fallback);
        var cache = Path.Combine(Base("XDG_CACHE_HOME", ".cache"), applicationId);
        return new(Path.Combine(Base("XDG_CONFIG_HOME", ".config"), applicationId), Path.Combine(Base("XDG_DATA_HOME", ".local/share"), applicationId), cache,
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { } runtime && Path.IsPathFullyQualified(runtime) ? Path.Combine(runtime, applicationId) : Path.Combine(cache, "run"), AppContext.BaseDirectory);
    }
}
internal static unsafe partial class LinuxImageNative
{
    // Public png_image version 1, from libpng 1.6 png.h. Its version field
    // negotiates the simplified ABI; no opaque png_struct layout is projected.
    [StructLayout(LayoutKind.Sequential)]
    internal struct PngImage
    {
        internal nint Opaque;
        internal uint Version, Width, Height, Format, Flags, ColormapEntries, WarningOrError;
        internal fixed byte Message[64];
    }
    [LibraryImport("libpng16.so.16")] internal static partial int png_image_begin_read_from_memory(ref PngImage image, byte* input, nuint length);
    [LibraryImport("libpng16.so.16")] internal static partial int png_image_finish_read(ref PngImage image, nint background, byte* output, int stride, nint colormap);
    [LibraryImport("libpng16.so.16")] internal static partial void png_image_free(ref PngImage image);
    [LibraryImport("libgdk_pixbuf-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial int gdk_pixbuf_savev(nint pixbuf, string filename, string type, nint keys, nint values, out nint error);
}
