using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Windows.Interop;

internal static partial class NativeMethods
{
    [LibraryImport("user32.dll", SetLastError = true)] internal static partial int SetWindowDisplayAffinity(nint window, uint affinity);
    [LibraryImport("user32.dll", SetLastError = true)] internal static partial int GetWindowDisplayAffinity(nint window, out uint affinity);
    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW", SetLastError = true)] internal static partial nint LoadCursor(nint instance, nint resource);
    [LibraryImport("user32.dll")] internal static partial nint SetCursor(nint cursor);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool SetCursorPos(int x, int y);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool ClipCursor(nint rectangle);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")] internal static partial short GetAsyncKeyState(int key);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool ReleaseCapture();
    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")] internal static partial nint SendMessage(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool FlashWindowEx(in FlashWindowInfo info);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool SetLayeredWindowAttributes(nint window, uint color, byte alpha, uint flags);
    [LibraryImport("ole32.dll", EntryPoint = "CoCreateInstance")] internal static partial int CreateTaskbar(in Guid clsid, nint outer, uint context, in Guid iid,
        [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ITaskbarList3>))] out ITaskbarList3 taskbar);
}

[StructLayout(LayoutKind.Sequential)]
internal struct FlashWindowInfo
{
    internal uint Size;
    internal nint Window;
    internal uint Flags;
    internal uint Count;
    internal uint Timeout;
}

// ITaskbarList, ITaskbarList2 and the used initial slots of ITaskbarList3.
[GeneratedComInterface, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
internal partial interface ITaskbarList3
{
    [PreserveSig] int HrInit();
    [PreserveSig] int AddTab(nint window);
    [PreserveSig] int DeleteTab(nint window);
    [PreserveSig] int ActivateTab(nint window);
    [PreserveSig] int SetActiveAlt(nint window);
    [PreserveSig] int MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    [PreserveSig] int SetProgressValue(nint window, ulong completed, ulong total);
    [PreserveSig] int SetProgressState(nint window, uint state);
    [PreserveSig] int RegisterTab(nint tab, nint owner);
    [PreserveSig] int UnregisterTab(nint tab);
    [PreserveSig] int SetTabOrder(nint tab, nint before);
    [PreserveSig] int SetTabActive(nint tab, nint owner, uint reserved);
    [PreserveSig] int ThumbBarAddButtons(nint window, uint count, nint buttons);
    [PreserveSig] int ThumbBarUpdateButtons(nint window, uint count, nint buttons);
    [PreserveSig] int ThumbBarSetImageList(nint window, nint images);
    [PreserveSig] int SetOverlayIcon(nint window, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
}
