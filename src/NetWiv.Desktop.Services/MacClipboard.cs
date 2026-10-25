using System.Runtime.InteropServices;
using System.Text;

namespace NetWiv.Desktop.Services;

public sealed partial class MacDesktopServices
{
    public ValueTask ClearClipboardAsync(CancellationToken beforeAdmission = default) => new(dispatcher.InvokeAsync(() =>
    {
        VerifyAccess();
        MacMenuDriver.Check(MacServiceNative.PasteboardClear(), "AppKit pasteboard clear");
        return true;
    }, beforeAdmission).AsTask());

    public ValueTask<string?> ReadClipboardTextAsync(CancellationToken beforeAdmission = default) => ReadClipboardAsync(0, beforeAdmission);
    public ValueTask<string?> ReadClipboardHtmlAsync(CancellationToken beforeAdmission = default) => ReadClipboardAsync(1, beforeAdmission);
    private unsafe ValueTask<string?> ReadClipboardAsync(int format, CancellationToken cancellation) => dispatcher.InvokeAsync(() =>
    {
        VerifyAccess();
        var bytes = MacServiceNative.PasteboardRead(format, out var length, out var present);
        try
        {
            if (present < 0) throw new InvalidOperationException("AppKit pasteboard read failed.");
            if (present == 0) return null;
            if (length > int.MaxValue) throw new InvalidDataException("The pasteboard text is too large.");
            return Encoding.UTF8.GetString(new ReadOnlySpan<byte>((void*)bytes, (int)length));
        }
        finally { MacServiceNative.Free(bytes); }
    }, cancellation);

    public ValueTask WriteClipboardTextAsync(string text, CancellationToken beforeAdmission = default) => WriteClipboardAsync(0, text, beforeAdmission);
    public ValueTask WriteClipboardHtmlAsync(string fragment, CancellationToken beforeAdmission = default) => WriteClipboardAsync(1, fragment, beforeAdmission);
    private unsafe ValueTask WriteClipboardAsync(int format, string text, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(text);
        var bytes = Encoding.UTF8.GetBytes(text);
        return new ValueTask(dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            fixed (byte* data = bytes)
                MacMenuDriver.Check(MacServiceNative.PasteboardWrite(format, data, (nuint)bytes.Length), "AppKit pasteboard write");
            return true;
        }, cancellation).AsTask());
    }

    public unsafe ValueTask<PixelBuffer?> ReadClipboardImageAsync(CancellationToken beforeAdmission = default) =>
        dispatcher.InvokeAsync<PixelBuffer?>(() =>
        {
            VerifyAccess();
            var pixels = MacServiceNative.PasteboardReadImage(out var width, out var height, out var length, out var present);
            try
            {
                if (present < 0) throw new InvalidOperationException("AppKit pasteboard image read failed.");
                return present == 0 ? null : CopyPixels(pixels, width, height, length);
            }
            finally { MacServiceNative.Free(pixels); }
        }, beforeAdmission);

    public unsafe ValueTask WriteClipboardImageAsync(PixelBuffer image, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        return new ValueTask(dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            fixed (byte* pixels = image.Pixels.Span)
                MacMenuDriver.Check(MacServiceNative.PasteboardWriteImage(pixels, image.Width, image.Height), "AppKit pasteboard image write");
            return true;
        }, beforeAdmission).AsTask());
    }

    public PixelBuffer DecodeImage(ReadOnlySpan<byte> encoded)
    {
        VerifyAccess();
        if (encoded.IsEmpty) throw new ArgumentException("Encoded image data is required.", nameof(encoded));
        if (encoded.Length >= 4 && encoded[..4].SequenceEqual(new byte[] { 0, 0, 1, 0 }))
        {
            var frame = IconImageDecoder.Select(encoded);
            var payload = encoded.Slice(frame.Offset, frame.Length);
            if (!IsPng(payload)) return IconImageDecoder.DecodeDib(payload, frame.Width, frame.Height);
            var image = DecodePng(payload);
            if (image.Width != frame.Width || image.Height != frame.Height)
                throw new InvalidDataException("The ICO frame dimensions do not match its directory.");
            return image;
        }
        if (!IsPng(encoded)) throw new NotSupportedException("Image decoding supports PNG and ICO input.");
        return DecodePng(encoded);
    }

    private static bool IsPng(ReadOnlySpan<byte> encoded) => encoded.Length >= 8 &&
        encoded[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

    private static unsafe PixelBuffer DecodePng(ReadOnlySpan<byte> encoded)
    {
        PngImageValidator.Validate(encoded);
        fixed (byte* bytes = encoded)
        {
            var pixels = MacServiceNative.ImageDecode(bytes, (nuint)encoded.Length, out var width, out var height, out var length);
            try { return CopyPixels(pixels, width, height, length); }
            finally { MacServiceNative.Free(pixels); }
        }
    }

    private static unsafe PixelBuffer CopyPixels(nint pixels, int width, int height, nuint length)
    {
        if (pixels == 0 || width <= 0 || height <= 0 || length > int.MaxValue ||
            length != checked((nuint)width * (nuint)height * 4))
            throw new InvalidDataException("AppKit could not decode a bounded RGBA image.");
        return new PixelBuffer(width, height, new ReadOnlySpan<byte>((void*)pixels, (int)length));
    }

    public AppDirectories GetDirectories(string applicationId)
    {
        VerifyAccess();
        ValidateApplicationId(applicationId);
        var data = Path.Combine(ReadDirectory(0), applicationId);
        return new AppDirectories(Path.Combine(data, "config"), data,
            Path.Combine(ReadDirectory(2), applicationId), Path.Combine(ReadDirectory(3), applicationId), ReadDirectory(4));
    }
    public string GetDirectory(DesktopFolder folder, string? applicationId = null)
    {
        VerifyAccess();
        return folder switch
        {
            DesktopFolder.Home => ReadDirectory(5),
            DesktopFolder.Desktop => ReadDirectory(6),
            DesktopFolder.Documents => ReadDirectory(7),
            DesktopFolder.Downloads => ReadDirectory(8),
            DesktopFolder.Music => ReadDirectory(9),
            DesktopFolder.Pictures => ReadDirectory(10),
            DesktopFolder.Videos => ReadDirectory(11),
            DesktopFolder.LocalData or DesktopFolder.RoamingData => ReadDirectory(0),
            DesktopFolder.Config => GetDirectories(RequireIdentity()).Config,
            DesktopFolder.Data => GetDirectories(RequireIdentity()).Data,
            DesktopFolder.Cache => GetDirectories(RequireIdentity()).Cache,
            DesktopFolder.Runtime => GetDirectories(RequireIdentity()).Runtime,
            DesktopFolder.Resources => ReadDirectory(4),
            DesktopFolder.Temp => ReadDirectory(3),
            DesktopFolder.Public => ReadDirectory(12),
            DesktopFolder.Templates => throw new PlatformNotSupportedException("macOS does not define a user Templates directory."),
            DesktopFolder.AppLog => Path.Combine(ReadDirectory(13), "Logs", ValidIdentity()),
            DesktopFolder.Font => Path.Combine(ReadDirectory(13), "Fonts"),
            DesktopFolder.Executable => throw new PlatformNotSupportedException("macOS does not define a user Executable directory."),
            _ => throw new ArgumentOutOfRangeException(nameof(folder))
        };
        string RequireIdentity() => applicationId ?? throw new ArgumentException("An application identity is required for an application directory.", nameof(applicationId));
        string ValidIdentity() { var value = RequireIdentity(); ValidateApplicationId(value); return value; }
    }
    private static string ReadDirectory(int kind)
    {
        var value = MacServiceNative.Directory(kind);
        try { return Marshal.PtrToStringUTF8(value) ?? throw new InvalidOperationException("The requested AppKit directory is unavailable."); }
        finally { MacServiceNative.Free(value); }
    }
    private static void ValidateApplicationId(string applicationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationId);
        if (applicationId.Length > 255 || applicationId is "." or ".." ||
            applicationId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
            throw new ArgumentException("The application identity must be a single ASCII directory component.", nameof(applicationId));
    }
}
