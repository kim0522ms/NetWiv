using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

public sealed partial class WindowsDesktopBackend
{
    [ThreadStatic] private static WindowsDesktopBackend? focusThreadOwner;
    private nint focusHook;
    private uint focusThreadId;

    private unsafe void InstallFocusHook()
    {
        focusThreadId = GetCurrentThreadId();
        if (focusThreadId == 0 || focusThreadOwner is not null)
            throw new InvalidOperationException("The native UI thread already has a focus-policy owner.");
        focusThreadOwner = this;
        focusHook = SetWindowsHookEx(5, (nint)(delegate* unmanaged[Stdcall]<int, nuint, nint, nint>)&FocusHook, 0, focusThreadId);
        if (focusHook != 0) return;
        focusThreadOwner = null;
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
    }

    private void UninstallFocusHook()
    {
        nint hook = focusHook;
        focusHook = 0;
        try
        {
            if (hook != 0 && !UnhookWindowsHookEx(hook))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally
        {
            if (ReferenceEquals(focusThreadOwner, this)) focusThreadOwner = null;
            focusThreadId = 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint FocusHook(int code, nuint target, nint previous)
    {
        // This hook belongs only to the explicit native UI thread, never the desktop.
        // Do not inspect keyboard/mouse hook codes or call application/COM callbacks.
        if (code is 5 or 9 && focusThreadOwner is { } owner)
        {
            using var scope = UiExecutionContext.Suppress();
            try
            {
                if (GetCurrentThreadId() == owner.focusThreadId && WindowsWindow.RejectNativeFocus(owner, (nint)target, code == 9 ? previous : 0, code == 5))
                    return 1;
            }
            catch (Exception error)
            {
                // Never unwind managed exceptions through the native callback. Wake the
                // existing shutdown path without executing user work inside the hook.
                owner._failure ??= error;
                Interlocked.Exchange(ref owner._stopRequested, 1);
                if (owner._wakeWindow != 0) NativeMethods.PostMessage(owner._wakeWindow, WakeMessage, 0, 0);
                return 1;
            }
        }
        return CallNextHookEx(0, code, target, previous);
    }

    [LibraryImport("kernel32.dll")] private static partial uint GetCurrentThreadId();
    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)] private static partial nint SetWindowsHookEx(int kind, nint callback, nint module, uint thread);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UnhookWindowsHookEx(nint hook);
    [LibraryImport("user32.dll")] private static partial nint CallNextHookEx(nint hook, int code, nuint target, nint previous);
}
