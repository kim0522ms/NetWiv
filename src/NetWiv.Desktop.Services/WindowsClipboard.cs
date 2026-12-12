using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace NetWiv.Desktop.Services;

public sealed unsafe partial class WindowsDesktopServices
{
    /// <summary>Retries a busy clipboard without blocking the UI. No read occurs until explicitly requested.</summary>
    public ValueTask<string?> ReadClipboardTextAsync(CancellationToken beforeAdmission = default) =>
        WindowsClipboard.RetryAsync(dispatcher, () => { VerifyAccess(); return WindowsClipboard.ReadText(window); }, beforeAdmission);

    public ValueTask<string?> ReadClipboardHtmlAsync(CancellationToken beforeAdmission = default) =>
        WindowsClipboard.RetryAsync(dispatcher, () => { VerifyAccess(); return WindowsClipboard.ReadHtml(window); }, beforeAdmission);

    public ValueTask<PixelBuffer?> ReadClipboardImageAsync(CancellationToken beforeAdmission = default) =>
        WindowsClipboard.RetryAsync(dispatcher, () => { VerifyAccess(); return WindowsClipboard.ReadImage(window); }, beforeAdmission);

    public ValueTask WriteClipboardImageAsync(PixelBuffer image, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        var bytes = WindowsDibPixels.Encode(image);
        return WindowsClipboard.RetryWriteAsync(dispatcher,
            () => { VerifyAccess(); return WindowsClipboard.Write(window, 17, bytes); }, beforeAdmission);
    }

    public ValueTask ClearClipboardAsync(CancellationToken beforeAdmission = default) => WindowsClipboard.RetryWriteAsync(dispatcher,
        () => { VerifyAccess(); return WindowsClipboard.Clear(window); }, beforeAdmission);

    /// <summary>Replaces clipboard contents. Once the OS write starts, cancellation does not undo it.</summary>
    public ValueTask WriteClipboardTextAsync(string text, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Contains('\0')) throw new ArgumentException("Clipboard text cannot contain NUL.", nameof(text));
        var bytes = Encoding.Unicode.GetBytes(text + '\0');
        return WindowsClipboard.RetryWriteAsync(dispatcher,
            () => { VerifyAccess(); return WindowsClipboard.Write(window, 13, bytes); }, beforeAdmission);
    }

    /// <summary>Publishes CF_HTML with UTF-8 byte offsets. Replaces previous clipboard formats.</summary>
    public ValueTask WriteClipboardHtmlAsync(string fragment, CancellationToken beforeAdmission = default)
    {
        var bytes = WindowsClipboard.EncodeHtml(fragment);
        return WindowsClipboard.RetryWriteAsync(dispatcher,
            () => { VerifyAccess(); return WindowsClipboard.WriteHtml(window, bytes); }, beforeAdmission);
    }
}

internal readonly record struct ClipboardAttempt<T>(bool Opened, T Value, int Error = 0);

internal static partial class WindowsClipboard
{
    internal static ClipboardAttempt<bool> Clear(nint owner)
    {
        if (!OpenClipboard(owner)) return new(false, false, Marshal.GetLastPInvokeError());
        try
        {
            if (!EmptyClipboard()) throw WindowsMenuDriver.LastError("EmptyClipboard");
            return new(true, true);
        }
        finally { CloseClipboard(); }
    }
    internal static unsafe ClipboardAttempt<PixelBuffer?> ReadImage(nint owner)
    {
        if (!OpenClipboard(owner)) return new(false, null, Marshal.GetLastPInvokeError());
        try
        {
            uint format = IsClipboardFormatAvailable(17) ? 17u : IsClipboardFormatAvailable(8) ? 8u : 0;
            if (format == 0) return new(true, null);
            var memory = GetClipboardData(format);
            if (memory == 0) throw WindowsMenuDriver.LastError("GetClipboardData");
            var length = GlobalSize(memory);
            if (length > int.MaxValue) throw new InvalidDataException("Clipboard image allocation is too large.");
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw WindowsMenuDriver.LastError("GlobalLock");
            try { return new(true, WindowsDibPixels.Decode(new ReadOnlySpan<byte>((void*)pointer, (int)length))); }
            finally { GlobalUnlock(memory); }
        }
        finally { CloseClipboard(); }
    }
    internal static async ValueTask<T> RetryAsync<T>(IUiDispatcher dispatcher, Func<ClipboardAttempt<T>> attempt, CancellationToken token)
    {
        for (var i = 0; ; i++)
        {
            var result = await dispatcher.InvokeAsync(attempt, token).ConfigureAwait(false);
            if (result.Opened) return result.Value;
            if (i == 7) throw new Win32Exception(result.Error, "The clipboard remained busy.");
            await Task.Delay(10, token).ConfigureAwait(false);
        }
    }

    internal static async ValueTask RetryWriteAsync(IUiDispatcher dispatcher, Func<ClipboardAttempt<bool>> attempt, CancellationToken token)
        => await RetryAsync(dispatcher, attempt, token).ConfigureAwait(false);

    internal static unsafe ClipboardAttempt<string?> ReadText(nint owner)
    {
        if (!OpenClipboard(owner)) return new(false, null, Marshal.GetLastPInvokeError());
        try
        {
            if (!IsClipboardFormatAvailable(13)) return new(true, null);
            var memory = GetClipboardData(13);
            if (memory == 0) throw WindowsMenuDriver.LastError("GetClipboardData");
            var length = GlobalSize(memory);
            if (length > int.MaxValue || (length & 1) != 0) throw new InvalidDataException("Invalid Unicode clipboard allocation.");
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw WindowsMenuDriver.LastError("GlobalLock");
            try
            {
                var chars = new ReadOnlySpan<char>((void*)pointer, (int)length / 2);
                var end = chars.IndexOf('\0');
                if (end < 0) throw new InvalidDataException("Clipboard text is not NUL terminated.");
                return new(true, chars[..end].ToString());
            }
            finally { GlobalUnlock(memory); }
        }
        finally { CloseClipboard(); }
    }

    internal static unsafe ClipboardAttempt<string?> ReadHtml(nint owner)
    {
        var format = HtmlFormat();
        if (!OpenClipboard(owner)) return new(false, null, Marshal.GetLastPInvokeError());
        try
        {
            if (!IsClipboardFormatAvailable(format)) return new(true, null);
            var memory = GetClipboardData(format);
            if (memory == 0) throw WindowsMenuDriver.LastError("GetClipboardData");
            var length = GlobalSize(memory);
            if (length > int.MaxValue) throw new InvalidDataException("HTML clipboard allocation is too large.");
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw WindowsMenuDriver.LastError("GlobalLock");
            try { return new(true, DecodeHtml(new ReadOnlySpan<byte>((void*)pointer, (int)length))); }
            finally { GlobalUnlock(memory); }
        }
        finally { CloseClipboard(); }
    }

    internal static ClipboardAttempt<bool> WriteHtml(nint owner, byte[] data) => Write(owner, HtmlFormat(), data);

    internal static unsafe ClipboardAttempt<bool> Write(nint owner, uint format, byte[] bytes)
    {
        if (!OpenClipboard(owner)) return new(false, false, Marshal.GetLastPInvokeError());
        nint memory = 0;
        try
        {
            memory = GlobalAlloc(2, (nuint)bytes.Length);
            if (memory == 0) throw WindowsMenuDriver.LastError("GlobalAlloc");
            var pointer = GlobalLock(memory);
            if (pointer == 0) throw WindowsMenuDriver.LastError("GlobalLock");
            try { bytes.CopyTo(new Span<byte>((void*)pointer, bytes.Length)); }
            finally { GlobalUnlock(memory); }
            if (!EmptyClipboard()) throw WindowsMenuDriver.LastError("EmptyClipboard");
            if (SetClipboardData(format, memory) == 0) throw WindowsMenuDriver.LastError("SetClipboardData");
            memory = 0; // SetClipboardData transfers HGLOBAL ownership to Windows.
            return new(true, true);
        }
        finally
        {
            if (memory != 0) GlobalFree(memory);
            CloseClipboard();
        }
    }

    internal static byte[] EncodeHtml(string fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        if (fragment.Contains('\0')) throw new ArgumentException("HTML cannot contain NUL.", nameof(fragment));
        const string prefix = "<html><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";
        const string template = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        var startHtml = Encoding.UTF8.GetByteCount(string.Format(CultureInfo.InvariantCulture, template, 0, 0, 0, 0));
        var startFragment = checked(startHtml + Encoding.UTF8.GetByteCount(prefix));
        var endFragment = checked(startFragment + Encoding.UTF8.GetByteCount(fragment));
        var endHtml = checked(endFragment + Encoding.UTF8.GetByteCount(suffix));
        var header = string.Format(CultureInfo.InvariantCulture, template, startHtml, endHtml, startFragment, endFragment);
        return Encoding.UTF8.GetBytes(header + prefix + fragment + suffix + '\0');
    }

    internal static string DecodeHtml(ReadOnlySpan<byte> bytes)
    {
        // Inspect only the header for offsets; arbitrary HTML may contain the same words.
        var header = Encoding.ASCII.GetString(bytes[..Math.Min(bytes.Length, 4096)]);
        int Offset(string label)
        {
            foreach (var line in header.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.StartsWith(label, StringComparison.Ordinal)) continue;
                if (!int.TryParse(line.AsSpan(label.Length), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
                    CultureInfo.InvariantCulture, out var offset))
                    throw new InvalidDataException("CF_HTML contains an invalid fragment offset.");
                return offset;
            }
            throw new InvalidDataException("CF_HTML is missing a fragment offset.");
        }
        var start = Offset("StartFragment:");
        var finish = Offset("EndFragment:");
        if (start < 0 || finish < start || finish > bytes.Length) throw new InvalidDataException("CF_HTML fragment is outside the allocation.");
        return new UTF8Encoding(false, true).GetString(bytes[start..finish]);
    }

    private static uint HtmlFormat()
    {
        var format = RegisterClipboardFormatW("HTML Format");
        if (format == 0) throw WindowsMenuDriver.LastError("RegisterClipboardFormat");
        return format;
    }
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool OpenClipboard(nint owner);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseClipboard();
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EmptyClipboard();
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsClipboardFormatAvailable(uint format);
    [LibraryImport("user32", SetLastError = true)] private static partial nint GetClipboardData(uint format);
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetClipboardData(uint format, nint memory);
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterClipboardFormatW(string name);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint GlobalAlloc(uint flags, nuint bytes);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint GlobalLock(nint memory);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GlobalUnlock(nint memory);
    [LibraryImport("kernel32")] private static partial nint GlobalFree(nint memory);
    [LibraryImport("kernel32")] private static partial nuint GlobalSize(nint memory);
}
