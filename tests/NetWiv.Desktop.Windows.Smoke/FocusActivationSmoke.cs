using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;

internal static partial class NativeDragFixture
{
    private const nuint ActivationInput = 0x4E575646;
    private static nint activationWindow;
    private static int activationReleased;

    internal static void CheckOwnedPopupFocus(nint owner)
    {
        // A popup's owner is not its native parent. The thread-local policy hook
        // must not inherit a backend window policy through the popup owner link.
        nint popup = NativeMethods.CreateWindow(0, "EDIT", "Owned focus popup", 0x80800000,
            100, 100, 180, 80, owner, 0, NativeMethods.GetModuleHandle(null), 0);
        if (popup == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            NativeMethods.ShowWindow(popup, 5);
            SetFocus(popup);
            if (NativeMethods.GetForegroundWindow() != popup || GetFocus() != popup)
                throw new InvalidOperationException("The focus policy intercepted an independently owned popup.");
        }
        finally { NativeMethods.Check(NativeMethods.DestroyWindow(popup)); }
    }

    internal static unsafe void ActivateOwnedWindow(nint window)
    {
        Check(GetCursorPos(out Point original));
        uint thread = GetWindowThreadProcessId(window, out uint process);
        if (thread == 0 || process != Environment.ProcessId)
            throw new InvalidOperationException("Activation requires a fixture-owned window.");
        if (Interlocked.CompareExchange(ref activationWindow, window, 0) != 0)
            throw new InvalidOperationException("An owned activation is already in progress.");
        Volatile.Write(ref activationReleased, 0);
        nint hook = 0;
        bool topmost = (unchecked((uint)NativeMethods.GetWindowLongPtr(window, -20)) & 8) != 0;
        bool releaseButton = false;
        try
        {
            hook = SetWindowsHookEx(7, (nint)(delegate* unmanaged[Stdcall]<int, nuint, nint, nint>)&ObserveActivationMouse, 0, thread);
            if (hook == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            Check(SetWindowPos(window, -1, 0, 0, 0, 0, 0x13));
            Check(NativeMethods.GetWindowRect(window, out var bounds));
            Point point = new() { X = bounds.Left + (bounds.Right - bounds.Left) / 2, Y = bounds.Top + (int)(16 * GetDpiForWindow(window) / 96) };
            if (SendMessage(window, 0x0084, 0, (nint)((point.Y << 16) | (point.X & 0xffff))) != 2)
                throw new InvalidOperationException("Owned activation requires an exposed native titlebar.");
            Check(SetCursorPos(point.X, point.Y));
            // Never inject a click unless the exact owned top-level window is under it.
            if (GetAncestor(WindowFromPoint(point), 2) != window)
                throw new InvalidOperationException("Owned focus prerequisite is obscured; no input was injected.");
            ClickInput* clicks = stackalloc ClickInput[2];
            clicks[0] = new() { Flags = 2, ExtraInfo = ActivationInput };
            clicks[1] = new() { Flags = 4, ExtraInfo = ActivationInput };
            uint accepted = SendInput(2, clicks, sizeof(ClickInput));
            releaseButton = accepted == 1;
            if (accepted != 2)
                throw new InvalidOperationException("Windows did not admit the owned pointer activation prerequisite.");
            var timeout = Stopwatch.StartNew();
            // SendInput queues delivery. An already-active window is not an acknowledgement:
            // restoring the cursor before the owned button-up can click an unrelated window.
            while (Volatile.Read(ref activationReleased) == 0 && timeout.Elapsed < TimeSpan.FromSeconds(3)) Thread.Sleep(10);
            if (Volatile.Read(ref activationReleased) == 0)
                throw new InvalidOperationException("Owned activation did not receive its pointer release.");
            if (NativeMethods.GetForegroundWindow() != window)
                throw new InvalidOperationException("Owned pointer activation did not establish the focus prerequisite.");
        }
        finally
        {
            try
            {
                if (releaseButton)
                {
                    ClickInput up = new() { Flags = 4 };
                    if (SendInput(1, &up, sizeof(ClickInput)) != 1)
                        throw new InvalidOperationException("Windows could not release the fixture's admitted pointer button.");
                }
            }
            finally
            {
                try
                {
                    if (hook != 0) Check(UnhookWindowsHookEx(hook));
                }
                finally
                {
                    Interlocked.Exchange(ref activationWindow, 0);
                    try { if (IsWindow(window)) Check(SetWindowPos(window, topmost ? -1 : -2, 0, 0, 0, 0, 0x13)); }
                    finally { Check(SetCursorPos(original.X, original.Y)); }
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe nint ObserveActivationMouse(int code, nuint message, nint data)
    {
        if (code >= 0 && message is 0x0202 or 0x00A2)
        {
            var mouse = (ActivationMouse*)data;
            if (mouse->ExtraInfo == ActivationInput && GetAncestor(mouse->Window, 2) == Volatile.Read(ref activationWindow))
                Volatile.Write(ref activationReleased, 1);
        }
        return CallNextHookEx(0, code, message, data);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationMouse
    {
        internal Point Point;
        internal nint Window;
        internal uint HitTest;
        internal nuint ExtraInfo;
    }

    // Win32 INPUT containing MOUSEINPUT, x64 ABI. No keyboard/global capture is used.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct ClickInput
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal int X;
        [FieldOffset(12)] internal int Y;
        [FieldOffset(16)] internal uint Data;
        [FieldOffset(20)] internal uint Flags;
        [FieldOffset(24)] internal uint Time;
        [FieldOffset(32)] internal nuint ExtraInfo;
    }

    internal static unsafe void TypeOwnedKey(nint root, nint expectedFocus, char value)
    {
        // GetFocus is deliberately queried on the native UI thread immediately before
        // injecting actual keyboard input; no direct WM_CHAR routing or global capture.
        if (NativeMethods.GetForegroundWindow() != root || GetFocus() != expectedFocus
            || GetAncestor(expectedFocus, 2) != root)
            throw new InvalidOperationException("The owned keyboard routing prerequisite changed; no key was injected.");
        KeyInput* keys = stackalloc KeyInput[2];
        keys[0] = new() { Type = 1, Scan = value, Flags = 4 };
        keys[1] = new() { Type = 1, Scan = value, Flags = 6 };
        uint accepted = SendInput(2, keys, sizeof(KeyInput));
        if (accepted == 1)
        {
            KeyInput up = keys[1];
            if (SendInput(1, &up, sizeof(KeyInput)) != 1)
                throw new InvalidOperationException("Windows could not release the fixture's admitted keyboard input.");
        }
        if (accepted != 2) throw new InvalidOperationException("Windows did not admit the owned keyboard routing fixture.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct KeyInput
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal ushort VirtualKey;
        [FieldOffset(10)] internal ushort Scan;
        [FieldOffset(12)] internal uint Flags;
        [FieldOffset(16)] internal uint Time;
        [FieldOffset(24)] internal nuint ExtraInfo;
    }

    [LibraryImport("user32.dll", SetLastError = true)] private static unsafe partial uint SendInput(uint count, void* inputs, int size);
    [LibraryImport("user32.dll")] private static partial nint SetFocus(nint window);
    [LibraryImport("user32.dll")] private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)] private static partial nint SetWindowsHookEx(int kind, nint callback, nint module, uint thread);
    [LibraryImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UnhookWindowsHookEx(nint hook);
    [LibraryImport("user32.dll")] private static partial nint CallNextHookEx(nint hook, int code, nuint message, nint data);
}
