using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    public unsafe PixelBuffer DecodeImage(ReadOnlySpan<byte> encoded)
    {
        VerifyAccess();
        var png = encoded.Length >= 8 && encoded[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ico = encoded.Length >= 4 && encoded[..4].SequenceEqual(new byte[] { 0, 0, 1, 0 });
        if (!png && !ico) throw new InvalidDataException("Only PNG and ICO encoded images are supported.");
        var loader = LinuxImageNative.gdk_pixbuf_loader_new();
        var state = new DecodeState();
        var root = GCHandle.ToIntPtr(GCHandle.Alloc(state));
        var signal = LinuxNative.g_signal_connect_data(loader, "size-prepared", (nint)(delegate* unmanaged[Cdecl]<nint, int, int, nint, void>)&ImageSize, root, 0, 0);
        try
        {
            fixed (byte* data = encoded)
                if (LinuxImageNative.gdk_pixbuf_loader_write(loader, (nint)data, (nuint)encoded.Length, out var error) == 0)
                    throw LinuxNative.Error(error, "Image decoding");
            if (LinuxImageNative.gdk_pixbuf_loader_close(loader, out var closeError) == 0) throw LinuxNative.Error(closeError, "Image decoding");
            if (state.TooLarge) throw new InvalidDataException("Decoded images must fit within 256 MiB of RGBA pixels.");
            var pixbuf = LinuxImageNative.gdk_pixbuf_loader_get_pixbuf(loader);
            if (pixbuf == 0) throw new InvalidDataException("The image did not contain pixels.");
            return CopyPixbuf(pixbuf);
        }
        finally
        {
            LinuxNative.g_signal_handler_disconnect(loader, signal);
            LinuxNative.g_object_unref(loader);
            GCHandle.FromIntPtr(root).Free();
        }
    }
    private sealed class DecodeState { internal bool TooLarge; }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ImageSize(nint loader, int width, int height, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var state = (DecodeState)GCHandle.FromIntPtr(data).Target!;
        if (width <= 0 || height <= 0 || (long)width * height > 64 * 1024 * 1024)
        {
            state.TooLarge = true;
            LinuxImageNative.gdk_pixbuf_loader_set_size(loader, 1, 1);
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
internal static partial class LinuxImageNative
{
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial nint gdk_pixbuf_loader_new();
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial int gdk_pixbuf_loader_write(nint loader, nint bytes, nuint length, out nint error);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial int gdk_pixbuf_loader_close(nint loader, out nint error);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial nint gdk_pixbuf_loader_get_pixbuf(nint loader);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] internal static partial void gdk_pixbuf_loader_set_size(nint loader, int width, int height);
    [LibraryImport("libgdk_pixbuf-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial int gdk_pixbuf_savev(nint pixbuf, string filename, string type, nint keys, nint values, out nint error);
}
