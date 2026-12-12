using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow
{
    private unsafe void ForwardPointer(uint message, uint id)
    {
        bool cancelled = message == 0x024c;
        if (cancelled && !_capturedPointers.Contains(id)) return;
        if (!NativeMethods.GetPointerInfo(id, out PointerInfo native) || native.Kind is not (2 or 3))
        { if (cancelled) _capturedPointers.Remove(id); return; }
        if (cancelled) { native.Flags = (native.Flags & ~0x50000u) | 0x28000; message = 0x0245; }
        if (message == 0x0246)
        {
            FocusCompositionInput();
            if (NativeMethods.SetPointerCapture(Handle, id)) _capturedPointers.Add(id);
        }
        try
        {
            NativeMethods.GetPointerDeviceRects(native.Device, out Rect device, out Rect display);
            PointerTouchInfo? touch = native.Kind == 2 && NativeMethods.GetPointerTouchInfo(id, out PointerTouchInfo capturedTouch) ? capturedTouch : null;
            PointerPenInfo? pen = native.Kind == 3 && NativeMethods.GetPointerPenInfo(id, out PointerPenInfo capturedPen) ? capturedPen : null;
            ForwardPointerPacket(message, native, device, display, touch, pen);
        }
        finally
        {
            if (message == 0x0247 || cancelled)
            { _capturedPointers.Remove(id); NativeMethods.ReleasePointerCapture(id); }
        }
    }

    internal unsafe void ForwardPointerPacket(uint message, PointerInfo native, Rect device, Rect display, PointerTouchInfo? touch, PointerPenInfo? pen)
    {
        ThrowIfClosed();
        if (_composition is null) throw new NotSupportedException("Native pointer forwarding requires composition hosting.");
        nint info = 0;
        try
        {
            NativeMethods.Check(((IEnvironment3)_environment!).CreatePointerInfo(out info));
            // ICoreWebView2PointerInfo has get/put pairs in this exact public SDK order.
            SetPointerUInt(info, 0, native.Kind); SetPointerUInt(info, 1, native.Id);
            SetPointerUInt(info, 2, native.FrameId); SetPointerUInt(info, 3, native.Flags);
            SetPointerRect(info, 4, device); SetPointerRect(info, 5, display);
            Point pixel = native.Pixel, raw = native.PixelRaw;
            NativeMethods.Check(NativeMethods.ScreenToClient(Handle, ref pixel));
            NativeMethods.Check(NativeMethods.ScreenToClient(Handle, ref raw));
            SetPointerPoint(info, 6, pixel); SetPointerPoint(info, 7, native.Himetric);
            SetPointerPoint(info, 8, raw); SetPointerPoint(info, 9, native.HimetricRaw);
            SetPointerUInt(info, 10, native.Time); SetPointerUInt(info, 11, native.HistoryCount);
            SetPointerUInt(info, 12, unchecked((uint)native.InputData)); SetPointerUInt(info, 13, native.KeyStates);
            NativeMethods.Check(((delegate* unmanaged[Stdcall]<nint, ulong, int>)CompositionAbi.Slot(info, 32))(info, native.PerformanceCount));
            SetPointerUInt(info, 15, unchecked((uint)native.ButtonChange));
            if (pen is { } penInfo)
            {
                SetPointerUInt(info, 16, penInfo.Flags); SetPointerUInt(info, 17, penInfo.Mask);
                SetPointerUInt(info, 18, penInfo.Pressure); SetPointerUInt(info, 19, penInfo.Rotation);
                SetPointerUInt(info, 20, unchecked((uint)penInfo.TiltX)); SetPointerUInt(info, 21, unchecked((uint)penInfo.TiltY));
            }
            if (touch is { } touchInfo)
            {
                SetPointerUInt(info, 22, touchInfo.Flags); SetPointerUInt(info, 23, touchInfo.Mask);
                Rect contact = touchInfo.Contact, contactRaw = touchInfo.ContactRaw;
                OffsetContact(ref contact); OffsetContact(ref contactRaw);
                SetPointerRect(info, 24, contact); SetPointerRect(info, 25, contactRaw);
                SetPointerUInt(info, 26, touchInfo.Orientation); SetPointerUInt(info, 27, touchInfo.Pressure);
            }
            NativeMethods.Check(_composition!.SendPointerInput(message, info));
        }
        finally { CompositionAbi.Release(ref info); }
    }

    private void OffsetContact(ref Rect rect)
    {
        Point first = new() { X = rect.Left, Y = rect.Top }, last = new() { X = rect.Right, Y = rect.Bottom };
        NativeMethods.Check(NativeMethods.ScreenToClient(Handle, ref first));
        NativeMethods.Check(NativeMethods.ScreenToClient(Handle, ref last));
        rect = new Rect { Left = first.X, Top = first.Y, Right = last.X, Bottom = last.Y };
    }
    private static unsafe void SetPointerUInt(nint info, int property, uint value) => NativeMethods.Check(
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)CompositionAbi.Slot(info, 4 + property * 2))(info, value));
    private static unsafe void SetPointerPoint(nint info, int property, Point value) => NativeMethods.Check(
        ((delegate* unmanaged[Stdcall]<nint, Point, int>)CompositionAbi.Slot(info, 4 + property * 2))(info, value));
    private static unsafe void SetPointerRect(nint info, int property, Rect value) => NativeMethods.Check(
        ((delegate* unmanaged[Stdcall]<nint, Rect, int>)CompositionAbi.Slot(info, 4 + property * 2))(info, value));
}
