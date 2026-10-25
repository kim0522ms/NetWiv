using System.Runtime.InteropServices;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;
using NetWiv.Desktop.Windows.Interop;

internal static partial class Program
{
    private static void RunCursorScenario()
    {
        foreach (uint dpi in new uint[] { 96, 144, 192 })
        {
            using var open = WindowsCursor.Create(CursorIcon.Grab, dpi);
            using var closed = WindowsCursor.Create(CursorIcon.Grabbing, dpi);
            VerifyCursorBitmap(open, CursorIcon.Grab);
            VerifyCursorBitmap(closed, CursorIcon.Grabbing);
            var first = WindowsCursor.Rasterize(CursorIcon.Grab, open.Width, open.Height);
            var second = WindowsCursor.Rasterize(CursorIcon.Grabbing, closed.Width, closed.Height);
            if (first.And.AsSpan().SequenceEqual(second.And) || first.Xor.AsSpan().SequenceEqual(second.Xor))
                throw new InvalidOperationException("Open and closed native hands lost their distinct silhouettes.");
        }
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using DesktopApplication app = builder.Build();
        Task startupTask = Task.CompletedTask;
        try { app.Run(session => new ValueTask(startupTask = Exercise(session))); }
        finally { startupTask.GetAwaiter().GetResult(); }

        async Task Exercise(DesktopSession session)
        {
            try
            {
                var page = new WebViewOptions { ExternalDrop = ExternalDropMode.NativeFiles, ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("<!doctype html><title>Owned cursor fixture</title>"))) };
                DesktopWindow window = await session.CreateWindowAsync(new WindowOptions { Id = "cursor-owned", Visible = false }, page);
                nint hwnd = ((INativeWindowHandle)window.Host).Handle;
                nint previous = 0;
                foreach (CursorIcon icon in new[] { CursorIcon.Grab, CursorIcon.Grabbing, CursorIcon.Grab, CursorIcon.Default, CursorIcon.Grabbing, CursorIcon.Pointer })
                {
                    await window.SetCursorAsync(icon);
                    nint current = await Select();
                    bool custom = icon is CursorIcon.Grab or CursorIcon.Grabbing;
                    if (current == 0 || custom && current == previous) throw new InvalidOperationException("Native cursor replacement did not select a new hand.");
                    if (previous != 0) RejectDestroyedCursor(previous);
                    previous = custom ? current : 0;
                    if (!custom) AssertLiveCursor(current);
                }
                nint shared = await Select();
                await window.SetCursorAsync(CursorIcon.Grab);
                nint hand = await Select();
                // Exercise the native DPI notification handler without changing monitor/system settings.
                await session.Dispatcher.InvokeAsync(() =>
                {
                    unsafe
                    {
                        NativeMethods.Check(NativeMethods.GetWindowRect(hwnd, out Rect bounds));
                        NativeMethods.SendMessage(hwnd, 0x02e0, 192 | (192u << 16), (nint)(&bounds));
                    }
                    return true;
                });
                nint scaled = await Select();
                if (scaled == hand) throw new InvalidOperationException("Native DPI notification retained the old hand cursor.");
                RejectDestroyedCursor(hand);
                await session.Dispatcher.InvokeAsync(() =>
                {
                    using var expected = WindowsCursor.Create(CursorIcon.Grab, 192);
                    if (!GetCursorIconInfo(scaled, out CursorIconInfo actual)) throw new InvalidOperationException("DPI-refreshed native cursor is unavailable.");
                    try
                    {
                        if (actual.HotX != expected.Width / 2 || actual.HotY != expected.Height / 2) throw new InvalidOperationException("DPI refresh did not use the notification's physical cursor size.");
                    }
                    finally { if (actual.Mask != 0) DeleteCursorBitmap(actual.Mask); if (actual.Color != 0) DeleteCursorBitmap(actual.Color); }
                    return true;
                });
                hand = scaled;
                await window.SetCursorVisibleAsync(false);
                if (await Select() != 0) throw new InvalidOperationException("Hiding the native hand did not select a null cursor.");
                AssertLiveCursor(hand);
                await window.SetCursorVisibleAsync(true);
                if (await Select() != hand) throw new InvalidOperationException("Visibility toggling replaced or discarded the owned hand.");
                await window.CloseAsync();
                RejectDestroyedCursor(hand);
                AssertLiveCursor(shared); // LoadCursor handles survive custom replacement and window cleanup.
                bool rejected = false;
                try { await window.SetCursorAsync(CursorIcon.Grabbing); }
                catch (ObjectDisposedException) { rejected = true; }
                catch (InvalidOperationException) { rejected = true; }
                if (!rejected) throw new InvalidOperationException("Closed cursor owner accepted a mutation.");
                if (await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0) throw new InvalidOperationException("Cursor fixture retained a closed native window.");

                async ValueTask<nint> Select() => await session.Dispatcher.InvokeAsync(() =>
                {
                    if (NativeMethods.SendMessage(hwnd, 0x0020, (nuint)hwnd, 1) != 1) throw new InvalidOperationException("Owned client WM_SETCURSOR was not handled.");
                    return WindowsCursor.Current;
                });
            }
            finally { await session.StopAsync(); }
        }
    }

    private static unsafe void VerifyCursorBitmap(WindowsCursor cursor, CursorIcon icon)
    {
        if (!GetCursorIconInfo(cursor.Value, out CursorIconInfo info)) throw new InvalidOperationException("Owned cursor has no native icon metadata.");
        nint dc = 0;
        try
        {
            if (info.Icon != 0 || info.Color != 0 || info.HotX != cursor.Width / 2 || info.HotY != cursor.Height / 2)
                throw new InvalidOperationException("Native monochrome cursor identity or hotspot was wrong.");
            if (GetCursorBitmap(info.Mask, sizeof(CursorBitmap), out CursorBitmap bitmap) != sizeof(CursorBitmap) || bitmap.Width != cursor.Width || bitmap.Height != cursor.Height * 2)
                throw new InvalidOperationException("DPI-sized native AND/XOR bitmap dimensions were wrong.");
            int stride = (cursor.Width + 31) / 32 * 4;
            var bits = new byte[stride * bitmap.Height];
            var header = new CursorBitmapInfo { Size = 40, Width = cursor.Width, Height = -bitmap.Height, Planes = 1, Bits = 1, White = 0x00ffffff };
            dc = CreateCursorMemoryDc(0);
            if (dc == 0) throw new InvalidOperationException("Cannot create an owned cursor bitmap readback DC.");
            fixed (byte* pixels = bits)
                if (GetCursorBitmapBits(dc, info.Mask, 0, (uint)bitmap.Height, pixels, ref header, 0) != bitmap.Height)
                    throw new InvalidOperationException("Native cursor bitmap readback was incomplete.");
            var expected = WindowsCursor.Rasterize(icon, cursor.Width, cursor.Height);
            int packedStride = (cursor.Width + 15) / 16 * 2;
            for (int y = 0; y < cursor.Height; y++)
                for (int x = 0; x < cursor.Width; x++)
                {
                    int bit = 0x80 >> (x % 8), index = y * packedStride + x / 8;
                    if ((bits[y * stride + x / 8] & bit) != (expected.And[index] & bit) ||
                        (bits[(y + cursor.Height) * stride + x / 8] & bit) != (expected.Xor[index] & bit))
                        throw new InvalidOperationException("Native cursor pixels differ from the owned DPI-scaled raster.");
                }
        }
        finally
        {
            if (dc != 0) DeleteCursorMemoryDc(dc);
            if (info.Mask != 0) DeleteCursorBitmap(info.Mask);
            if (info.Color != 0) DeleteCursorBitmap(info.Color);
        }
    }

    private static void AssertLiveCursor(nint cursor)
    {
        if (!GetCursorIconInfo(cursor, out CursorIconInfo info)) throw new InvalidOperationException("A live cursor was destroyed prematurely.");
        if (info.Mask != 0) DeleteCursorBitmap(info.Mask);
        if (info.Color != 0) DeleteCursorBitmap(info.Color);
    }

    private static void RejectDestroyedCursor(nint cursor)
    {
        if (!GetCursorIconInfo(cursor, out CursorIconInfo info)) return;
        if (info.Mask != 0) DeleteCursorBitmap(info.Mask);
        if (info.Color != 0) DeleteCursorBitmap(info.Color);
        throw new InvalidOperationException("A retired custom cursor handle remained live.");
    }

    [StructLayout(LayoutKind.Sequential)] private struct CursorIconInfo { internal int Icon; internal uint HotX, HotY; internal nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorBitmap { internal int Type, Width, Height, Stride; internal ushort Planes, Bits; internal nint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorBitmapInfo
    { internal uint Size; internal int Width, Height; internal ushort Planes, Bits; internal uint Compression, ImageSize; internal int XPels, YPels; internal uint Colors, Important, Black, White; }
    [LibraryImport("user32.dll", EntryPoint = "GetIconInfo")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorIconInfo(nint cursor, out CursorIconInfo info);
    [LibraryImport("gdi32.dll", EntryPoint = "GetObjectW")] private static partial int GetCursorBitmap(nint bitmap, int size, out CursorBitmap value);
    [LibraryImport("gdi32.dll", EntryPoint = "CreateCompatibleDC")] private static partial nint CreateCursorMemoryDc(nint source);
    [LibraryImport("gdi32.dll", EntryPoint = "DeleteDC")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteCursorMemoryDc(nint dc);
    [LibraryImport("gdi32.dll", EntryPoint = "GetDIBits")] private static unsafe partial int GetCursorBitmapBits(nint dc, nint bitmap, uint first, uint count, byte* pixels, ref CursorBitmapInfo info, uint usage);
    [LibraryImport("gdi32.dll", EntryPoint = "DeleteObject")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteCursorBitmap(nint bitmap);
}
