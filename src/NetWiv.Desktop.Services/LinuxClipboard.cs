using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Concurrent;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    private static long nextClipboardRead;
    private static readonly ConcurrentDictionary<nint, IClipboardRead> ClipboardReads = new();
    private readonly HashSet<nint> clipboardReads = [];
    internal int PendingClipboardReadCount => clipboardReads.Count;
    private static nint Clipboard => LinuxNative.gtk_clipboard_get(LinuxNative.gdk_atom_intern("CLIPBOARD", 0));
    public async ValueTask ClearClipboardAsync(CancellationToken beforeAdmission = default)
    {
        await dispatcher.InvokeAsync(() => { VerifyAccess(); LinuxNative.gtk_clipboard_clear(Clipboard); return true; }, beforeAdmission);
    }
    public async ValueTask<string?> ReadClipboardTextAsync(CancellationToken token = default)
    {
        var task = await dispatcher.InvokeAsync(() => StartRead<string>(token, 0), token);
        return await task.ConfigureAwait(false);
    }
    public async ValueTask<string?> ReadClipboardHtmlAsync(CancellationToken token = default)
    {
        var task = await dispatcher.InvokeAsync(() => StartRead<string>(token, 1), token);
        return await task.ConfigureAwait(false);
    }
    public async ValueTask<PixelBuffer?> ReadClipboardImageAsync(CancellationToken token = default)
    {
        var task = await dispatcher.InvokeAsync(() => StartRead<PixelBuffer>(token, 2), token);
        return await task.ConfigureAwait(false);
    }
    public async ValueTask WriteClipboardTextAsync(string text, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Contains('\0')) throw new ArgumentException("Clipboard text cannot contain NUL.", nameof(text));
        await dispatcher.InvokeAsync(() => { VerifyAccess(); LinuxNative.gtk_clipboard_set_text(Clipboard, text, -1); return true; }, token);
    }
    public async ValueTask WriteClipboardHtmlAsync(string html, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        await dispatcher.InvokeAsync(() => { VerifyAccess(); PublishHtml(html); return true; }, token);
    }
    public async ValueTask WriteClipboardImageAsync(PixelBuffer image, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            var pixbuf = CreatePixbuf(image);
            try { LinuxNative.gtk_clipboard_set_image(Clipboard, pixbuf); }
            finally { LinuxNative.g_object_unref(pixbuf); }
            return true;
        }, token);
    }

    private unsafe Task<T?> StartRead<T>(CancellationToken token, int kind)
    {
        VerifyAccess();
        var read = new ClipboardRead<T>(this, token);
        var id = Interlocked.Increment(ref nextClipboardRead);
        if (id <= 0 || id > nint.MaxValue) throw new InvalidOperationException("Clipboard operation IDs are exhausted.");
        var root = (nint)id;
        ClipboardReads.TryAdd(root, read);
        clipboardReads.Add(root);
        if (kind == 0) LinuxNative.gtk_clipboard_request_text(Clipboard, (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&TextReady, root);
        else if (kind == 1) LinuxNative.gtk_clipboard_request_contents(Clipboard, LinuxNative.gdk_atom_intern("text/html", 0), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&HtmlReady, root);
        else LinuxNative.gtk_clipboard_request_image(Clipboard, (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&ImageReady, root);
        return read.Completion.Task;
    }
    private interface IClipboardRead { void Stop(); }
    private sealed class ClipboardRead<T> : IClipboardRead
    {
        internal LinuxDesktopServices Owner { get; }
        internal TaskCompletionSource<T?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationTokenRegistration Cancellation { get; }
        internal ClipboardRead(LinuxDesktopServices owner, CancellationToken token)
        { Owner = owner; Cancellation = token.Register(() => Completion.TrySetCanceled(token)); }
        public void Stop() { Completion.TrySetCanceled(); Cancellation.Dispose(); }
    }
    private static void CompleteRead<T>(nint data, Func<T?> read)
    {
        if (!ClipboardReads.TryRemove(data, out var pending)) return;
        var state = (ClipboardRead<T>)pending;
        try { if (!state.Completion.Task.IsCompleted) state.Completion.TrySetResult(read()); }
        catch (Exception error) { state.Completion.TrySetException(error); }
        finally { state.Cancellation.Dispose(); state.Owner.clipboardReads.Remove(data); }
    }
    private void CancelClipboardReads()
    {
        foreach (var id in clipboardReads) if (ClipboardReads.TryRemove(id, out var read)) read.Stop();
        clipboardReads.Clear();
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void TextReady(nint clipboard, nint text, nint data)
    { using var scope = UiExecutionContext.Suppress(); CompleteRead<string>(data, () => text == 0 ? null : LinuxNative.Utf8(text)); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void HtmlReady(nint clipboard, nint selection, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        CompleteRead<string>(data, () =>
        {
            var length = LinuxNative.gtk_selection_data_get_length(selection);
            return length < 0 ? null : new UTF8Encoding(false, true).GetString(new ReadOnlySpan<byte>((void*)LinuxNative.gtk_selection_data_get_data(selection), length));
        });
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ImageReady(nint clipboard, nint pixbuf, nint data)
    { using var scope = UiExecutionContext.Suppress(); CompleteRead<PixelBuffer>(data, () => pixbuf == 0 ? null : CopyPixbuf(pixbuf)); }

    [StructLayout(LayoutKind.Sequential)]
    private struct TargetEntry { internal nint Target; internal uint Flags, Info; }
    private sealed record HtmlData(LinuxDesktopServices Owner, byte[] Bytes);
    private unsafe void PublishHtml(string html)
    {
        var root = GCHandle.ToIntPtr(GCHandle.Alloc(new HtmlData(this, Encoding.UTF8.GetBytes(html))));
        var target = Marshal.StringToCoTaskMemUTF8("text/html");
        try
        {
            var entry = new TargetEntry { Target = target };
            if (LinuxNative.gtk_clipboard_set_with_data(Clipboard, (nint)(&entry), 1,
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, uint, nint, void>)&GetHtml,
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&ClearHtml, root) == 0)
            { GCHandle.FromIntPtr(root).Free(); throw new InvalidOperationException("GTK could not own the clipboard selection."); }
            htmlOwner = root;
        }
        finally { Marshal.FreeCoTaskMem(target); }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void GetHtml(nint clipboard, nint selection, uint info, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var state = (HtmlData)GCHandle.FromIntPtr(data).Target!;
        fixed (byte* bytes = state.Bytes)
            LinuxNative.gtk_selection_data_set(selection, LinuxNative.gdk_atom_intern("text/html", 0), 8, (nint)bytes, state.Bytes.Length);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ClearHtml(nint clipboard, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var root = GCHandle.FromIntPtr(data);
        var state = (HtmlData)root.Target!;
        if (state.Owner.htmlOwner == data) state.Owner.htmlOwner = 0;
        root.Free();
    }
    internal static unsafe nint CreatePixbuf(PixelBuffer image)
    {
        var pixbuf = LinuxNative.gdk_pixbuf_new(0, 1, 8, image.Width, image.Height);
        if (pixbuf == 0) throw new InvalidOperationException("GdkPixbuf allocation failed.");
        var stride = LinuxNative.gdk_pixbuf_get_rowstride(pixbuf);
        var pixels = (byte*)LinuxNative.gdk_pixbuf_get_pixels(pixbuf);
        for (var y = 0; y < image.Height; y++) image.Pixels.Span.Slice(y * image.Stride, image.Width * 4).CopyTo(new Span<byte>(pixels + y * stride, image.Width * 4));
        return pixbuf;
    }
    internal static unsafe PixelBuffer CopyPixbuf(nint pixbuf)
    {
        var width = LinuxNative.gdk_pixbuf_get_width(pixbuf);
        var height = LinuxNative.gdk_pixbuf_get_height(pixbuf);
        var channels = LinuxNative.gdk_pixbuf_get_n_channels(pixbuf);
        var stride = LinuxNative.gdk_pixbuf_get_rowstride(pixbuf);
        if (channels is not (3 or 4) || width <= 0 || height <= 0 || checked(width * channels) > stride) throw new InvalidDataException("Unsupported GdkPixbuf layout.");
        var bytes = new byte[checked(width * height * 4)];
        var source = (byte*)LinuxNative.gdk_pixbuf_get_pixels(pixbuf);
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++)
        {
            var offset = (y * width + x) * 4;
            for (var c = 0; c < 3; c++) bytes[offset + c] = source[y * stride + x * channels + c];
            bytes[offset + 3] = channels == 4 ? source[y * stride + x * channels + 3] : (byte)255;
        }
        return new PixelBuffer(width, height, bytes);
    }
}
