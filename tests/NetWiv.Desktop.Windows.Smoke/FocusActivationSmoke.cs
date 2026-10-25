using System.Diagnostics;
using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;

internal static partial class NativeDragFixture
{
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
        bool topmost = (unchecked((uint)NativeMethods.GetWindowLongPtr(window, -20)) & 8) != 0;
        bool releaseButton = false;
        try
        {
            Check(SetWindowPos(window, -1, 0, 0, 0, 0, 0x13));
            Point point = Center(window);
            Check(SetCursorPos(point.X, point.Y));
            // Never inject a click unless the exact owned top-level window is under it.
            if (GetAncestor(WindowFromPoint(point), 2) != window)
                throw new InvalidOperationException("Owned focus prerequisite is obscured; no input was injected.");
            ClickInput* clicks = stackalloc ClickInput[2];
            clicks[0] = new() { Flags = 2 };
            clicks[1] = new() { Flags = 4 };
            uint accepted = SendInput(2, clicks, sizeof(ClickInput));
            releaseButton = accepted == 1;
            if (accepted != 2)
                throw new InvalidOperationException("Windows did not admit the owned pointer activation prerequisite.");
            var timeout = Stopwatch.StartNew();
            while (NativeMethods.GetForegroundWindow() != window && timeout.Elapsed < TimeSpan.FromSeconds(3)) Thread.Sleep(10);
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
                try { if (IsWindow(window)) Check(SetWindowPos(window, topmost ? -1 : -2, 0, 0, 0, 0, 0x13)); }
                finally { Check(SetCursorPos(original.X, original.Y)); }
            }
        }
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
}
