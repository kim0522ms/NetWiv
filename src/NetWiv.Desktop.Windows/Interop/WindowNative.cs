using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Windows.Interop;

internal static partial class NativeMethods
{
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)] internal static partial nint GetWindowLongPtr(nint window, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] internal static partial nint SetWindowLongPtr(nint window, int index, nint value);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool IsWindowVisible(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool IsWindowEnabled(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool EnableWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool enabled);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool IsIconic(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool IsZoomed(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32.dll")] internal static partial nint SetFocus(nint window);
    [LibraryImport("user32.dll")] internal static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll")] internal static partial nint GetMenu(nint window);
    [LibraryImport("user32.dll", SetLastError = true)] internal static partial nint SetParent(nint child, nint parent);
    [LibraryImport("user32.dll")] internal static partial nint MonitorFromWindow(nint window, uint flags);
    [LibraryImport("user32.dll")] internal static partial nint MonitorFromPoint(Point point, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool EnumDisplayMonitors(nint dc, nint clip, delegate* unmanaged[Stdcall]<nint, nint, nint, nint, int> callback, nint data);
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool SetWindowPlacement(nint window, in WindowPlacement placement);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool ClientToScreen(nint window, ref Point point);
    [LibraryImport("dwmapi.dll")] internal static partial int DwmSetWindowAttribute(nint window, uint attribute, in int value, uint size);
    [LibraryImport("dwmapi.dll")] internal static partial int DwmGetWindowAttribute(nint window, uint attribute, out int value, uint size);
    [LibraryImport("dwmapi.dll")] internal static partial int DwmExtendFrameIntoClientArea(nint window, in Margins margins);
}

[StructLayout(LayoutKind.Sequential)]
internal struct MonitorInfo
{
    internal uint Size;
    internal Rect Monitor;
    internal Rect Work;
    internal uint Flags;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WindowPlacement
{
    internal uint Length;
    internal uint Flags;
    internal uint ShowCommand;
    internal Point MinPosition;
    internal Point MaxPosition;
    internal Rect NormalPosition;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MinMaxInfo
{
    internal Point Reserved;
    internal Point MaxSize;
    internal Point MaxPosition;
    internal Point MinTrack;
    internal Point MaxTrack;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Margins
{
    internal int Left;
    internal int Right;
    internal int Top;
    internal int Bottom;
}
