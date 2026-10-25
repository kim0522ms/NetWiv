using NetWiv.Desktop.Services;

namespace NetWiv.Desktop.Bindings;

public sealed record ClipboardTextRequest(string Text);
public sealed record GuestNotificationRequest(string Title, string Body, NotificationSound Sound = NotificationSound.Default,
    string? SoundName = null, string? IconName = null, string? ImageToken = null,
    NotificationForegroundPresentation ForegroundPresentation = NotificationForegroundPresentation.Banner);
public sealed record ShortcutRegisterRequest(ShortcutKey Key, ShortcutModifiers Modifiers, string? WindowId = null);
public enum ShortcutEventState { Pressed, Released }
public sealed record GuestShortcutEvent(ShortcutEventState State);
public sealed record MenuPopupRequest(string Token, string? WindowId = null, PhysicalPoint? Position = null);
public sealed record MenuCapabilityInfo(bool Popup, bool ApplicationMenu, MenuAction[] SupportedActions);
public sealed record TrayMenuAttachedRequest(string Token, bool Attached);
public sealed record TrayMenuPolicyRequest(string Token, TrayMenuPolicy Policy);
