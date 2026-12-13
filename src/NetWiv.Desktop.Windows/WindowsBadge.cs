using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

internal static partial class WindowsBadge
{
    // Draw into a 32-bit DIB. GDI writes RGB, so restore opacity before creating the taskbar icon.
    internal static unsafe nint Create(string text)
    {
        if (text.Length > 3 || text.Any(char.IsControl))
            throw new ArgumentException("Windows taskbar badges support up to three printable UTF-16 units.", nameof(text));
        const int size = 32;
        var header = new BitmapHeader { Size = 40, Width = size, Height = -size, Planes = 1, Bits = 32 };
        var dc = CreateCompatibleDC(0);
        if (dc == 0) throw new InvalidOperationException("Cannot create the badge drawing context.");
        nint bitmap = 0, mask = 0, font = 0;
        try
        {
            bitmap = CreateDIBSection(dc, ref header, 0, out var address, 0, 0);
            mask = CreateBitmap(size, size, 1, 1, 0);
            font = CreateFontW(text.Length switch { 1 => -25, 2 => -21, _ => -15 }, 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
            if (bitmap == 0 || mask == 0 || font == 0 || SelectObject(dc, bitmap) == 0 || SelectObject(dc, font) == 0)
                throw new InvalidOperationException("Cannot prepare the badge image.");
            var pixels = new Span<uint>((void*)address, size * size);
            pixels.Fill(0xCC2336);
            var rect = new Rect { Right = size, Bottom = size };
            if (SetBkMode(dc, 1) == 0 || SetTextColor(dc, 0xffffff) == uint.MaxValue ||
                DrawTextW(dc, text, text.Length, ref rect, 0x825) == 0 || GdiFlush() == 0)
                throw new InvalidOperationException("Cannot render the taskbar badge.");
            for (int i = 0; i < pixels.Length; i++) pixels[i] |= 0xff000000;
            var info = new IconInfo { IsIcon = 1, Mask = mask, Color = bitmap };
            var icon = CreateIconIndirect(ref info);
            return icon != 0 ? icon : throw new InvalidOperationException("Cannot create the taskbar icon.");
        }
        finally
        {
            DeleteDC(dc);
            if (font != 0) DeleteObject(font);
            if (bitmap != 0) DeleteObject(bitmap);
            if (mask != 0) DeleteObject(mask);
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapHeader { public uint Size; public int Width, Height; public ushort Planes, Bits; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public int IsIcon; public uint X, Y; public nint Mask, Color; }
    [LibraryImport("gdi32")] private static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32")] private static partial nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint pixels, nint section, uint offset);
    [LibraryImport("gdi32")] private static partial nint CreateBitmap(int width, int height, uint planes, uint bits, nint data);
    [LibraryImport("gdi32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateFontW(int height, int width, int angle, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint output, uint clip, uint quality, uint pitch, string face);
    [LibraryImport("gdi32")] private static partial nint SelectObject(nint dc, nint value);
    [LibraryImport("gdi32")] private static partial int SetBkMode(nint dc, int mode);
    [LibraryImport("gdi32")] private static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport("gdi32")] private static partial int GdiFlush();
    [LibraryImport("gdi32")] private static partial int DeleteDC(nint dc);
    [LibraryImport("gdi32")] private static partial int DeleteObject(nint value);
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial int DrawTextW(nint dc, string text, int count, ref Rect rect, uint format);
    [LibraryImport("user32")] private static partial nint CreateIconIndirect(ref IconInfo info);
    [LibraryImport("user32")] internal static partial int DestroyIcon(nint icon);
}
