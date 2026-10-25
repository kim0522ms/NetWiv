namespace NetWiv.Desktop.Services;

internal static class WindowsShortcutKeys
{
    internal static ShortcutModifiers Modifiers(Shortcut shortcut) =>
        (shortcut.Modifiers & ~ShortcutModifiers.Primary)
        | (shortcut.Modifiers.HasFlag(ShortcutModifiers.Primary) ? ShortcutModifiers.Control : 0);

    internal static uint VirtualKey(ShortcutKey key) => key switch
    {
        >= ShortcutKey.A and <= ShortcutKey.Z => (uint)(key - ShortcutKey.A) + 0x41,
        >= ShortcutKey.D0 and <= ShortcutKey.D9 => (uint)(key - ShortcutKey.D0) + 0x30,
        >= ShortcutKey.F1 and <= ShortcutKey.F24 => (uint)(key - ShortcutKey.F1) + 0x70,
        ShortcutKey.Enter => 0x0D, ShortcutKey.Escape => 0x1B, ShortcutKey.Tab => 9, ShortcutKey.Space => 0x20,
        ShortcutKey.Backspace => 8, ShortcutKey.Delete => 0x2E, ShortcutKey.Insert => 0x2D,
        ShortcutKey.Home => 0x24, ShortcutKey.End => 0x23, ShortcutKey.PageUp => 0x21, ShortcutKey.PageDown => 0x22,
        ShortcutKey.Left => 0x25, ShortcutKey.Right => 0x27, ShortcutKey.Up => 0x26, ShortcutKey.Down => 0x28,
        ShortcutKey.Minus => 0xBD, ShortcutKey.Equal => 0xBB, ShortcutKey.LeftBracket => 0xDB,
        ShortcutKey.RightBracket => 0xDD, ShortcutKey.Backslash => 0xDC, ShortcutKey.Semicolon => 0xBA,
        ShortcutKey.Quote => 0xDE, ShortcutKey.Comma => 0xBC, ShortcutKey.Period => 0xBE,
        ShortcutKey.Slash => 0xBF, ShortcutKey.Backquote => 0xC0,
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };
}
