namespace NetWiv.Desktop.Services;

internal static class MacShortcuts
{
    internal static Shortcut Normalize(Shortcut shortcut)
    {
        if (shortcut.Key == ShortcutKey.None) throw new ArgumentException("A shortcut requires a key.", nameof(shortcut));
        var modifiers = shortcut.Modifiers;
        if (modifiers.HasFlag(ShortcutModifiers.Primary))
            modifiers = (modifiers & ~ShortcutModifiers.Primary) | ShortcutModifiers.Super;
        return new Shortcut(shortcut.Key, modifiers);
    }

    internal static ulong MenuModifiers(Shortcut shortcut)
    {
        var modifiers = Normalize(shortcut).Modifiers;
        return (modifiers.HasFlag(ShortcutModifiers.Shift) ? 1UL << 17 : 0) |
               (modifiers.HasFlag(ShortcutModifiers.Control) ? 1UL << 18 : 0) |
               (modifiers.HasFlag(ShortcutModifiers.Alt) ? 1UL << 19 : 0) |
               (modifiers.HasFlag(ShortcutModifiers.Super) ? 1UL << 20 : 0);
    }

    internal static uint CarbonModifiers(Shortcut shortcut)
    {
        var modifiers = Normalize(shortcut).Modifiers;
        return (modifiers.HasFlag(ShortcutModifiers.Super) ? 1U << 8 : 0) |
               (modifiers.HasFlag(ShortcutModifiers.Shift) ? 1U << 9 : 0) |
               (modifiers.HasFlag(ShortcutModifiers.Alt) ? 1U << 11 : 0) |
               (modifiers.HasFlag(ShortcutModifiers.Control) ? 1U << 12 : 0);
    }

    internal static string MenuKey(ShortcutKey key)
    {
        if (key is >= ShortcutKey.A and <= ShortcutKey.Z) return ((char)('a' + key - ShortcutKey.A)).ToString();
        if (key is >= ShortcutKey.D0 and <= ShortcutKey.D9) return ((char)('0' + key - ShortcutKey.D0)).ToString();
        if (key is >= ShortcutKey.F1 and <= ShortcutKey.F24) return ((char)(0xF704 + key - ShortcutKey.F1)).ToString();
        return key switch
        {
            ShortcutKey.Enter => "\r", ShortcutKey.Escape => "\u001B", ShortcutKey.Tab => "\t", ShortcutKey.Space => " ",
            ShortcutKey.Backspace => "\b", ShortcutKey.Delete => "\uF728", ShortcutKey.Insert => "\uF727",
            ShortcutKey.Home => "\uF729", ShortcutKey.End => "\uF72B", ShortcutKey.PageUp => "\uF72C", ShortcutKey.PageDown => "\uF72D",
            ShortcutKey.Left => "\uF702", ShortcutKey.Right => "\uF703", ShortcutKey.Up => "\uF700", ShortcutKey.Down => "\uF701",
            ShortcutKey.Minus => "-", ShortcutKey.Equal => "=", ShortcutKey.LeftBracket => "[", ShortcutKey.RightBracket => "]",
            ShortcutKey.Backslash => "\\", ShortcutKey.Semicolon => ";", ShortcutKey.Quote => "'", ShortcutKey.Comma => ",",
            ShortcutKey.Period => ".", ShortcutKey.Slash => "/", ShortcutKey.Backquote => "`",
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
    }

    internal static uint CarbonKey(ShortcutKey key)
    {
        uint? special = key switch
        {
            ShortcutKey.Enter => 36, ShortcutKey.Tab => 48, ShortcutKey.Space => 49, ShortcutKey.Backspace => 51,
            ShortcutKey.Escape => 53, ShortcutKey.F17 => 64, ShortcutKey.F18 => 79, ShortcutKey.F19 => 80, ShortcutKey.F20 => 90,
            ShortcutKey.F5 => 96, ShortcutKey.F6 => 97, ShortcutKey.F7 => 98, ShortcutKey.F3 => 99, ShortcutKey.F8 => 100,
            ShortcutKey.F9 => 101, ShortcutKey.F11 => 103, ShortcutKey.F13 => 105, ShortcutKey.F16 => 106, ShortcutKey.F14 => 107,
            ShortcutKey.F10 => 109, ShortcutKey.F12 => 111, ShortcutKey.F15 => 113, ShortcutKey.Insert => 114,
            ShortcutKey.Home => 115, ShortcutKey.PageUp => 116, ShortcutKey.Delete => 117, ShortcutKey.F4 => 118,
            ShortcutKey.End => 119, ShortcutKey.F2 => 120, ShortcutKey.PageDown => 121, ShortcutKey.F1 => 122,
            ShortcutKey.Left => 123, ShortcutKey.Right => 124, ShortcutKey.Down => 125, ShortcutKey.Up => 126,
            _ => null
        };
        if (special is { } code) return code;
        if (key is >= ShortcutKey.F21 and <= ShortcutKey.F24)
            throw new NotSupportedException("Carbon has no native key code for F21 through F24.");
        if (MacServiceNative.KeycodeForCharacter(MenuKey(key), out var translated) == 0)
            throw new NotSupportedException("The current keyboard layout cannot map the requested logical shortcut key.");
        return translated;
    }
}
