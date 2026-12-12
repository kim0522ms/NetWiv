using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Windows.Interop;

internal static partial class NativeMethods
{
    [LibraryImport("ole32.dll")] internal static partial int OleInitialize(nint reserved);
    [LibraryImport("ole32.dll")] internal static partial void OleUninitialize();
    [LibraryImport("ole32.dll")] internal static partial int RegisterDragDrop(nint window, nint target);
    [LibraryImport("ole32.dll")] internal static partial int RevokeDragDrop(nint window);
    [LibraryImport("ole32.dll")] internal static partial void ReleaseStgMedium(ref StorageMedium medium);
    [LibraryImport("shell32.dll", EntryPoint = "DragQueryFileW")] internal static unsafe partial uint DragQueryFile(nint drop, uint index, char* path, uint length);
    [LibraryImport("dcomp.dll")] internal static partial int DCompositionCreateDevice2(nint device, in Guid iid, out nint composition);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool ScreenToClient(nint window, ref Point point);
    [LibraryImport("user32.dll")] internal static partial nint SetCapture(nint window);
    [LibraryImport("user32.dll")] internal static partial nint GetCapture();
    [LibraryImport("user32.dll")] internal static partial nint GetFocus();
    [LibraryImport("user32.dll")] internal static partial nint GetParent(nint window);
    [LibraryImport("user32.dll")] internal static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32.dll")] internal static partial nint WindowFromPoint(Point point);
    [LibraryImport("user32.dll")] internal static partial short GetKeyState(int key);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool TrackMouseEvent(ref TrackMouse info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GetPointerInfo(uint id, out PointerInfo info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GetPointerTouchInfo(uint id, out PointerTouchInfo info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GetPointerPenInfo(uint id, out PointerPenInfo info);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GetPointerDeviceRects(nint device, out Rect pointer, out Rect display);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool SetPointerCapture(nint window, uint id);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool ReleasePointerCapture(uint id);
    [LibraryImport("UIAutomationCore.dll")] internal static partial nint UiaReturnRawElementProvider(nint window, nuint wParam, nint lParam, nint provider);
}

[StructLayout(LayoutKind.Sequential)]
internal struct FormatEtc
{
    internal ushort Format;
    internal nint Target;
    internal uint Aspect;
    internal int Index;
    internal uint Medium;
}
[StructLayout(LayoutKind.Sequential)]
internal struct StorageMedium { internal uint Type; internal nint Global; internal nint ReleaseOwner; }
[StructLayout(LayoutKind.Sequential)]
internal struct TrackMouse { internal uint Size, Flags; internal nint Window; internal uint HoverTime; }
[StructLayout(LayoutKind.Sequential)]
internal struct PointerInfo
{
    internal uint Kind, Id, FrameId, Flags;
    internal nint Device, Window;
    internal Point Pixel, Himetric, PixelRaw, HimetricRaw;
    internal uint Time, HistoryCount;
    internal int InputData;
    internal uint KeyStates;
    internal ulong PerformanceCount;
    internal int ButtonChange;
}
[StructLayout(LayoutKind.Sequential)]
internal struct PointerTouchInfo
{
    internal PointerInfo Pointer;
    internal uint Flags, Mask;
    internal Rect Contact, ContactRaw;
    internal uint Orientation, Pressure;
}
[StructLayout(LayoutKind.Sequential)]
internal struct PointerPenInfo
{
    internal PointerInfo Pointer;
    internal uint Flags, Mask, Pressure, Rotation;
    internal int TiltX, TiltY;
}

// The small DirectComposition surface used here has fixed, public dcomp.h slots.
// Raw owned references are released synchronously on the same UI thread.
internal static unsafe class CompositionAbi
{
    internal static nint Slot(nint value, int slot) => (*(nint**)value)[slot];
    internal static void Release(ref nint value)
    {
        nint owned = value; value = 0;
        if (owned != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(owned, 2))(owned);
    }
    internal static void Commit(nint device) => NativeMethods.Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(device, 3))(device));
    internal static nint CreateTarget(nint device, nint window)
    {
        nint target;
        NativeMethods.Check(((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)Slot(device, 6))(device, window, 0, &target));
        return target;
    }
    internal static nint CreateVisual(nint device)
    {
        nint visual;
        NativeMethods.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(device, 7))(device, &visual));
        return visual;
    }
    internal static void SetRoot(nint target, nint visual) => NativeMethods.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(target, 3))(target, visual));
}
