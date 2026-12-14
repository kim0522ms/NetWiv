using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows;

internal static partial class NativeDragFixture
{
    internal static void ForwardOwnedPointer(WindowsWindow view, bool pen)
    {
        Point point = Center(view.Handle);
        uint kind = pen ? 3u : 2u;
        var packet = new PointerInfo
        {
            Kind = kind, Id = pen ? 43u : 42u, FrameId = 1, Flags = 0x12016,
            Pixel = new() { X = point.X, Y = point.Y }, PixelRaw = new() { X = point.X, Y = point.Y },
            Time = unchecked((uint)Environment.TickCount), HistoryCount = 1, ButtonChange = 1
        };
        var device = new NetWiv.Desktop.Windows.Interop.Rect { Right = 10000, Bottom = 10000 };
        var touch = new PointerTouchInfo
        {
            Pointer = packet, Mask = 7, Pressure = 512, Orientation = 90,
            Contact = new() { Left = point.X - 2, Top = point.Y - 2, Right = point.X + 2, Bottom = point.Y + 2 },
            ContactRaw = new() { Left = point.X - 2, Top = point.Y - 2, Right = point.X + 2, Bottom = point.Y + 2 }
        };
        var penInfo = new PointerPenInfo { Pointer = packet, Mask = 1, Pressure = 512 };
        int result = view.InputCallback(() =>
        {
            view.ForwardPointerPacket(0x0246, packet, device, device, pen ? null : touch, pen ? penInfo : null);
            packet.Flags = 0x42002; packet.FrameId++; packet.Time++; packet.ButtonChange = 2;
            view.ForwardPointerPacket(0x0247, packet, device, device, pen ? null : touch, pen ? penInfo : null);
        });
        if (result != 0) throw new InvalidOperationException("Native pointer packet mapping failed.");
    }

    private static readonly ConcurrentDictionary<nint, TaskCompletionSource> PointerControls = new();
    internal static unsafe nint CreatePointerControl(nint owner)
    {
        string name = "NetWiv.Smoke.Pointer." + Guid.NewGuid().ToString("N");
        fixed (char* className = name)
        {
            var definition = new WindowClass { Size = (uint)sizeof(WindowClass), ClassName = className,
                WindowProcedure = &PointerControlProcedure, Instance = NativeMethods.GetModuleHandle(null) };
            if (NativeMethods.RegisterClass(ref definition) == 0) throw new InvalidOperationException("Owned pointer control registration failed.");
        }
        Point point = Center(owner);
        nint control = CreateWindow(8, name, "Owned pointer baseline", 0x90000000, point.X - 60, point.Y - 40, 120, 80, owner, 0, NativeMethods.GetModuleHandle(null), 0);
        if (control == 0) throw new InvalidOperationException("Owned pointer control creation failed.");
        PointerControls[control] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return control;
    }
    internal static Task WaitForPointerControl(nint control) =>
        PointerControls[control].Task.WaitAsync(TimeSpan.FromSeconds(15));
    internal static void DestroyPointerControl(nint control) { PointerControls.TryRemove(control, out _); DestroyWindow(control); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint PointerControlProcedure(nint window, uint message, nuint wParam, nint lParam)
    {
        if (message == 0x0246 && PointerControls.TryGetValue(window, out var down)) down.TrySetResult(); // WM_POINTERDOWN
        return NativeMethods.DefWindowProc(window, message, wParam, lParam);
    }

    internal static unsafe void InjectOwnedPointer(nint window, bool pen, Task received, Func<Task>? released = null)
    {
        // Avoid the file picker at y=140 in the reparented document.
        Point point = released is null ? Center(window) : HostingPoint(window, 210, 220);
        if (WindowFromPoint(point) != window) throw new InvalidOperationException("Owned pointer target was covered.");
        uint kind = pen ? 3u : 2u;
        nint device = CreateSyntheticPointerDevice(kind, 1, 3);
        if (device == 0) throw new InvalidOperationException("Could not create owned synthetic pointer.");
        try
        {
            var input = new InjectedPointer { Type = kind };
            var pointer = new PointerInfo
            {
                Kind = kind, Id = 1, Pixel = new NetWiv.Desktop.Windows.Interop.Point { X = point.X, Y = point.Y },
                Flags = 0x00010006
            };
            if (pen)
            {
                input.Pen = new PointerPenInfo { Pointer = pointer, Mask = 1, Pressure = 512 };
                input.Pen.Pointer.Flags = 0x00020002; // Hover in range before contact.
                Check(InjectSyntheticPointerInput(device, &input, 1));
                input.Pen.Pointer.Flags = pointer.Flags;
            }
            else input.Touch = new PointerTouchInfo
            {
                Pointer = pointer, Mask = 7, Pressure = 512, Orientation = 90,
                Contact = new NetWiv.Desktop.Windows.Interop.Rect { Left = point.X - 2, Top = point.Y - 2, Right = point.X + 2, Bottom = point.Y + 2 }
            };
            Check(InjectSyntheticPointerInput(device, &input, 1));
            // Keep the device and contact alive until the application handles the down packet.
            received.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
            if (pen) input.Pen.Pointer.Flags = 0x00020006;
            else input.Touch.Pointer.Flags = 0x00020006;
            Check(InjectSyntheticPointerInput(device, &input, 1));
            if (pen) input.Pen.Pointer.Flags = 0x00040002;
            else input.Touch.Pointer.Flags = 0x00040000;
            Check(InjectSyntheticPointerInput(device, &input, 1));
            released?.Invoke().GetAwaiter().GetResult();
        }
        finally { DestroySyntheticPointerDevice(device); }
    }

    [StructLayout(LayoutKind.Explicit, Size = 152)]
    private struct InjectedPointer
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal PointerTouchInfo Touch;
        [FieldOffset(8)] internal PointerPenInfo Pen;
    }
    [LibraryImport("user32.dll")] private static partial nint CreateSyntheticPointerDevice(uint type, uint count, uint mode);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static unsafe partial bool InjectSyntheticPointerInput(nint device, InjectedPointer* pointers, uint count);
    [LibraryImport("user32.dll")] private static partial void DestroySyntheticPointerDevice(nint device);
}
