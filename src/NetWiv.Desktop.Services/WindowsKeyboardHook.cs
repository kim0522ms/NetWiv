using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

internal readonly record struct WindowsKeyboardEvent(uint Key, uint ScanCode, uint Flags);

/// <summary>One low-level hook per owning UI thread. Only modifiers and registered key matches are retained.</summary>
internal sealed unsafe partial class WindowsKeyboardHook
{
    [ThreadStatic] private static WindowsKeyboardHook? current;
    private WindowsDesktopServices[] owners = [];
    private nint hook;
    private uint modifiers;

    private WindowsKeyboardHook()
    {
        uint[] keys = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];
        for (var i = 0; i < keys.Length; i++) if ((GetAsyncKeyState((int)keys[i]) & 0x8000) != 0) modifiers |= 1u << i;
        hook = SetWindowsHookExW(13, &Callback, GetModuleHandleW(null), 0);
        if (hook == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "The keyboard release hook could not be installed.");
    }

    internal static IDisposable Subscribe(WindowsDesktopServices owner)
    {
        var instance = current ??= new WindowsKeyboardHook();
        if (instance.owners.Contains(owner)) throw new InvalidOperationException("The service already owns a keyboard hook subscription.");
        instance.owners = [.. instance.owners, owner];
        return new Subscription(instance, owner);
    }

    private void Remove(WindowsDesktopServices owner)
    {
        owners = owners.Where(o => o != owner).ToArray();
        if (owners.Length != 0) return;
        if (!UnhookWindowsHookEx(hook)) throw new Win32Exception(Marshal.GetLastPInvokeError(), "The keyboard release hook could not be removed.");
        hook = 0;
        current = null;
    }

    internal static void Process(uint message, WindowsKeyboardEvent key)
    {
        var instance = current;
        if (instance is null || message is not (0x100 or 0x101 or 0x104 or 0x105)) return;
        var released = message is 0x101 or 0x105;
        var mask = ModifierMask(key);
        if (mask != 0)
        {
            if (released) instance.modifiers &= ~mask; else instance.modifiers |= mask;
            return;
        }
        var effective = ShortcutModifiers.None;
        if ((instance.modifiers & 3) != 0) effective |= ShortcutModifiers.Shift;
        if ((instance.modifiers & 12) != 0) effective |= ShortcutModifiers.Control;
        if ((instance.modifiers & 48) != 0) effective |= ShortcutModifiers.Alt;
        if ((instance.modifiers & 192) != 0) effective |= ShortcutModifiers.Super;
        foreach (var owner in instance.owners) owner.ProcessKeyboard(key, released, effective);
    }

    private static uint ModifierMask(WindowsKeyboardEvent key) => key.Key switch
    {
        0xA0 => 1, 0xA1 => 2, 0xA2 => 4, 0xA3 => 8, 0xA4 => 16, 0xA5 => 32, 0x5B => 64, 0x5C => 128,
        0x10 => key.ScanCode == 0x36 ? 2u : 1u,
        0x11 => (key.Flags & 1) != 0 ? 8u : 4u,
        0x12 => (key.Flags & 1) != 0 ? 32u : 16u,
        _ => 0
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint Callback(int code, nuint wParam, nint lParam)
    {
        try
        {
            if (code >= 0)
            {
                var value = *(KeyboardData*)lParam;
                Process((uint)wParam, new WindowsKeyboardEvent(value.Key, value.ScanCode, value.Flags));
            }
        }
        catch (Exception error)
        {
            var instance = current;
            if (instance is not null) foreach (var owner in instance.owners) owner.KeyboardHookFailed(error);
        }
        return CallNextHookEx(0, code, wParam, lParam);
    }

    private sealed class Subscription(WindowsKeyboardHook owner, WindowsDesktopServices service) : IDisposable
    {
        private WindowsDesktopServices? active = service;
        public void Dispose()
        {
            var value = Interlocked.Exchange(ref active, null);
            if (value is not null) owner.Remove(value);
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardData
    { public uint Key; public uint ScanCode; public uint Flags; public uint Time; public nuint ExtraInfo; }
    [LibraryImport("user32", SetLastError = true)] private static partial nint SetWindowsHookExW(int kind, delegate* unmanaged[Stdcall]<int, nuint, nint, nint> callback, nint module, uint thread);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UnhookWindowsHookEx(nint hook);
    [LibraryImport("user32")] private static partial nint CallNextHookEx(nint hook, int code, nuint wParam, nint lParam);
    [LibraryImport("user32")] private static partial short GetAsyncKeyState(int key);
    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint GetModuleHandleW(string? name);
}

public sealed unsafe partial class WindowsDesktopServices
{
    private IDisposable? keyboardHook;
    private Dictionary<uint, ShortcutRegistration[]> keyboardBindings = [];

    private void RebuildKeyboardBindings() => keyboardBindings = hotkeys.Values.GroupBy(h => WindowsShortcutKeys.VirtualKey(h.Shortcut.Key))
        .ToDictionary(group => group.Key, group => group.ToArray());

    internal void ProcessKeyboard(WindowsKeyboardEvent key, bool released, ShortcutModifiers modifiers)
    {
        if (!keyboardBindings.TryGetValue(key.Key, out var bindings)) return;
        foreach (var lease in bindings)
        {
            if (lease.Disposed || lease.Failure is not null) continue;
            if (!released)
            {
                if (lease.Pressed || modifiers != WindowsShortcutKeys.Modifiers(lease.Shortcut)) continue;
                lease.Pressed = true; lease.ScanCode = key.ScanCode; lease.KeyFlags = key.Flags & 0x11;
                try { Queue(() => { if (!lease.Disposed && lease.Failure is null) lease.RaiseActivated(); }); }
                catch (Exception error) { lease.Fail(error); }
            }
            else if (lease.Pressed && lease.ScanCode == key.ScanCode && lease.KeyFlags == (key.Flags & 0x11))
            {
                lease.Pressed = false;
                try { Queue(() => { if (!lease.Disposed && lease.Failure is null) lease.RaiseReleased(); }); }
                catch (Exception error) { lease.Fail(error); }
            }
        }
    }

    internal void KeyboardHookFailed(Exception error)
    {
        foreach (var bindings in keyboardBindings.Values) foreach (var lease in bindings) lease.Fail(error);
    }
}
