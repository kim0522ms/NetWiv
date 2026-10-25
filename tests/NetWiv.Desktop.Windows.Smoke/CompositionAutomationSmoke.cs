using System.Runtime.InteropServices;

internal static partial class NativeDragFixture
{
    internal static unsafe void RequestAutomationFocus(nint window)
    {
        Guid clsid = new("ff48dba4-60ef-4201-aa87-54103eef594e"), iid = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
        Check(CoCreateInstance(in clsid, 0, 1, in iid, out nint automation));
        nint element = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)automation)[6])(automation, window, &element));
            // The native client can acknowledge a request without acquiring focus. The
            // caller checks actual foreground and browser focus, not this HRESULT alone.
            _ = ((delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)element)[3])(element);
        }
        finally { if (element != 0) Marshal.Release(element); Marshal.Release(automation); }
    }

    internal static unsafe void CheckAutomation(nint window)
    {
        Guid clsid = new("ff48dba4-60ef-4201-aa87-54103eef594e"), iid = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
        Check(CoCreateInstance(in clsid, 0, 1, in iid, out nint automation));
        nint element = 0, condition = 0, found = 0;
        nint name = Marshal.StringToBSTR("Click");
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)automation)[6])(automation, window, &element));
            var variant = new AutomationVariant { Type = 8, Pointer = name };
            Check(((delegate* unmanaged[Stdcall]<nint, int, AutomationVariant, nint*, int>)(*(nint**)automation)[23])(automation, 30005, variant, &condition));
            Check(((delegate* unmanaged[Stdcall]<nint, int, nint, nint*, int>)(*(nint**)element)[5])(element, 4, condition, &found));
            if (found == 0) throw new InvalidOperationException("UI Automation could not discover the owned composition button.");
            nint actual = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)found)[23])(found, &actual));
            try { if (Marshal.PtrToStringBSTR(actual) != "Click") throw new InvalidOperationException("UI Automation returned the wrong owned element."); }
            finally { if (actual != 0) Marshal.FreeBSTR(actual); }
        }
        finally
        {
            Marshal.FreeBSTR(name);
            if (found != 0) Marshal.Release(found);
            if (condition != 0) Marshal.Release(condition);
            if (element != 0) Marshal.Release(element);
            Marshal.Release(automation);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct AutomationVariant { [FieldOffset(0)] internal ushort Type; [FieldOffset(8)] internal nint Pointer; }
    [LibraryImport("ole32.dll")] private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint value);
}
