using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Windows;

// Original NetWiv monochrome hand silhouettes; no platform/theme cursor artwork is copied.
internal sealed partial class WindowsCursor : SafeHandle
{
    private const int DesignSize = 24;
    private static readonly string[] OpenHand =
    [
        "         XX", "        XooX XX", "        XooXXooX XX", "     XX XooXXooXXooX",
        "    XooXXooXXooXXooX", "    XooXXooXXooXXooX", "    XooXXooXXooXXooX", "    XooXXooXXooXXooX",
        "    XooXoooooooooooX", "    XooooooooooooooX", " XX XooooooooooooooX", "XooXXooooooooooooooX",
        "XoooXooooooooooooooX", " XoooooooooooooooooX", "  XooooooooooooooooX", "   XoooooooooooooooX",
        "    XooooooooooooooX", "     XooooooooooooX", "      XooooooooooX", "      XooooooooooX",
        "      XXXXXXXXXXXX", "", "", ""
    ];
    private static readonly string[] ClosedHand =
    [
        "", "", "", "", "", "        XXX XXX", "    XXXXoooXoooXXX", "   XoooXoooXoooXooX",
        "   XoooXoooXoooXooX", "   XoooXoooXoooXooX", "   XooooooooooooooX", "   XooooooooooooooX",
        "  XXooooooooooooooX", " XooXXXXooooooooooX", "XoooooooXoooooooooX", "XoooooooXoooooooooX",
        " XooooooXoooooooooX", "  XoooooooooooooooX", "   XoooooooooooooX", "    XoooooooooooX",
        "     XoooooooooX", "     XoooooooooX", "     XXXXXXXXXXX", ""
    ];

    private WindowsCursor(nint value, uint dpi, int width, int height) : base(0, ownsHandle: true)
    { SetHandle(value); Dpi = dpi; Width = width; Height = height; }

    public override bool IsInvalid => handle == 0;
    internal uint Dpi { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal nint Value => DangerousGetHandle();
    internal static nint Current => GetCursor();

    internal static unsafe WindowsCursor Create(CursorIcon icon, uint dpi)
    {
        if (icon is not (CursorIcon.Grab or CursorIcon.Grabbing)) throw new ArgumentOutOfRangeException(nameof(icon));
        int width = GetSystemMetricsForDpi(13, dpi), height = GetSystemMetricsForDpi(14, dpi);
        if (width <= 0 || height <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var (and, xor) = Rasterize(icon, width, height);
        fixed (byte* andBits = and, xorBits = xor)
        {
            nint cursor = CreateCursor(0, width / 2, height / 2, width, height, andBits, xorBits);
            if (cursor == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new WindowsCursor(cursor, dpi, width, height);
        }
    }

    internal static (byte[] And, byte[] Xor) Rasterize(CursorIcon icon, int width, int height)
    {
        string[] shape = icon switch { CursorIcon.Grab => OpenHand, CursorIcon.Grabbing => ClosedHand, _ => throw new ArgumentOutOfRangeException(nameof(icon)) };
        int stride = checked((width + 15) / 16 * 2); // CreateCursor monochrome rows are WORD aligned.
        var and = new byte[checked(stride * height)];
        var xor = new byte[and.Length];
        Array.Fill(and, (byte)255);
        for (int y = 0; y < height; y++)
        {
            string row = shape[y * DesignSize / height];
            for (int x = 0; x < width; x++)
            {
                int source = x * DesignSize / width;
                char pixel = source < row.Length ? row[source] : ' ';
                if (pixel == ' ') continue;
                int index = y * stride + x / 8;
                byte bit = (byte)(0x80 >> (x % 8));
                and[index] &= (byte)~bit;
                if (pixel == 'o') xor[index] |= bit;
            }
        }
        return (and, xor);
    }

    protected override bool ReleaseHandle() => DestroyCursor(handle);

    [LibraryImport("user32.dll", SetLastError = true)] private static unsafe partial nint CreateCursor(nint instance, int hotX, int hotY, int width, int height, byte* and, byte* xor);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyCursor(nint cursor);
    [LibraryImport("user32.dll")] private static partial nint GetCursor();
    [LibraryImport("user32.dll", SetLastError = true)] private static partial int GetSystemMetricsForDpi(int index, uint dpi);
}
