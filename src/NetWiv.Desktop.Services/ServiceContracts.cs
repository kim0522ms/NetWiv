namespace NetWiv.Desktop.Services;

public interface IDesktopTrayIcon : IDisposable
{
    event Action<TrayActivation>? Activated;
    void Update(string tooltip, MenuRoot? menu = null);
    void SetVisible(bool visible);
    void SetIcon(PixelBuffer pixels);
    void SetIconFile(string? path);
    TrayRectangle? GetRectangle();
}
public sealed record TrayRectangle(PhysicalPoint Position, PhysicalSize Size);
public enum TrayMenuPolicy { ContextOnly, PrimaryAndContext, None }
public enum TrayPointerEventKind { Click, DoubleClick, Enter, Move, Leave, KeyboardActivate, ContextMenu }
public enum TrayPointerButton { None, Left, Right, Middle }
public enum TrayPointerButtonState { None, Pressed, Released }
/// <summary>Native screen anchor captured at ingress. Keyboard context requests use the icon rectangle when needed.</summary>
public sealed record TrayPointerEvent(TrayPointerEventKind Kind, PhysicalPoint Position, TrayRectangle? Rectangle,
    TrayPointerButton Button = TrayPointerButton.None, TrayPointerButtonState State = TrayPointerButtonState.None);
public sealed record TrayInteractionCapabilities(bool PointerButtons, bool PointerTracking, bool KeyboardActivation,
    bool ClickMenuPolicy, bool EventCoordinates);
/// <summary>Optional interaction support. Absence does not imply these operations are supported.</summary>
public interface IInteractiveDesktopTrayIcon : IDesktopTrayIcon
{
    TrayInteractionCapabilities InteractionCapabilities { get; }
    event Action<TrayPointerEvent>? PointerEvent;
    void SetMenuPolicy(TrayMenuPolicy policy);
}

public interface IDesktopShortcutRegistration : IDisposable
{
    Shortcut Shortcut { get; }
    event Action? Activated;
    event Action? Released;
}

public sealed record TrayIconOptions
{
    public string Tooltip { get; init; } = "";
    public PixelBuffer? Icon { get; init; }
    public string? IconFile { get; init; }
    public MenuRoot? Menu { get; init; }
    public TrayMenuPolicy MenuPolicy { get; init; }
}

/// <summary>Host-only native application chooser for a single existing file.</summary>
public interface IOpenWithDialog
{
    /// <summary>Requests Open With. Completion does not attest to a selection or a successful application launch.</summary>
    ValueTask ShowOpenWithDialogAsync(string filePath, INativeWindowHandle? parent = null, CancellationToken beforeAdmission = default);
}

public interface IDesktopServices : IDisposable, IAsyncDisposable
{
    DesktopServiceCapabilities SupportedCapabilities { get; }
    DesktopMenus Menus { get; }
    IDesktopTrayIcon CreateTrayIcon(TrayIconOptions options);
    IReadOnlyList<IDesktopShortcutRegistration> RegisterShortcuts(params Shortcut[] shortcuts);
    ValueTask<IReadOnlyList<IDesktopShortcutRegistration>> RegisterShortcutsAsync(IReadOnlyList<Shortcut> shortcuts,
        INativeWindowHandle? parent = null, CancellationToken cancellationToken = default);
    ValueTask<string?> ReadClipboardTextAsync(CancellationToken beforeAdmission = default);
    ValueTask<string?> ReadClipboardHtmlAsync(CancellationToken beforeAdmission = default);
    ValueTask<PixelBuffer?> ReadClipboardImageAsync(CancellationToken beforeAdmission = default);
    ValueTask WriteClipboardTextAsync(string text, CancellationToken beforeAdmission = default);
    ValueTask WriteClipboardHtmlAsync(string fragment, CancellationToken beforeAdmission = default);
    ValueTask WriteClipboardImageAsync(PixelBuffer image, CancellationToken beforeAdmission = default);
    ValueTask ClearClipboardAsync(CancellationToken beforeAdmission = default);
    ValueTask<FileDialogResult> ShowFileDialogAsync(FileDialogOptions options, INativeWindowHandle? parent = null, CancellationToken cancellationToken = default);
    ValueTask<MessageDialogResult> ShowMessageDialogAsync(MessageDialogOptions options, INativeWindowHandle? parent = null, CancellationToken cancellationToken = default);
    ValueTask<NotificationReceipt> SendNotificationAsync(NotificationOptions notification, CancellationToken beforeAdmission = default);
    PixelBuffer DecodeImage(ReadOnlySpan<byte> encoded);
    AppDirectories GetDirectories(string applicationId);
    string GetDirectory(DesktopFolder folder, string? applicationId = null);
}
public enum DesktopFolder { Home, Desktop, Documents, Downloads, Music, Pictures, Videos, LocalData, RoamingData, Config, Data, Cache, Runtime, Resources, Temp, Public, Templates, AppLog, Executable, Font }

/// <summary>Immutable row-major RGBA8 pixels, straight alpha, with tightly packed rows.</summary>
public sealed class PixelBuffer
{
    private readonly byte[] pixels;
    public PixelBuffer(int width, int height, ReadOnlySpan<byte> rgba)
    {
        Validate(width, height, rgba.Length);
        Width = width;
        Height = height;
        pixels = rgba.ToArray();
    }
    private PixelBuffer(byte[] ownedPixels, int width, int height)
    {
        Validate(width, height, ownedPixels.Length);
        Width = width; Height = height; pixels = ownedPixels;
    }
    // Only newly allocated decoder output may transfer ownership; callers must
    // neither retain nor mutate the array after this call. Public construction copies.
    internal static PixelBuffer TakeOwnership(int width, int height, byte[] rgba) => new(rgba, width, height);
    private static void Validate(int width, int height, int length)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (length != checked(checked(width * height) * 4)) throw new ArgumentException("RGBA data does not match the dimensions.", "rgba");
    }
    public int Width { get; }
    public int Height { get; }
    public int Stride => checked(Width * 4);
    public ReadOnlyMemory<byte> Pixels => pixels;
}

public enum FileDialogKind { OpenFile, OpenFiles, OpenFolder, SaveFile, OpenFolders }
public sealed record FileDialogFilter(string Name, IReadOnlyList<string> Extensions);
public sealed record FileDialogOptions
{
    public FileDialogKind Kind { get; init; }
    public string? Title { get; init; }
    public string? InitialDirectory { get; init; }
    public string? SuggestedFileName { get; init; }
    public IReadOnlyList<FileDialogFilter> Filters { get; init; } = [];
}
public enum DialogOutcome { Accepted, CancelledByUser }
public sealed record FileDialogResult(DialogOutcome Outcome, IReadOnlyList<string> Paths);
public enum MessageDialogButtons { Ok, OkCancel, YesNo, YesNoCancel }
public enum MessageDialogIcon { None, Information, Warning, Error }
public sealed record MessageDialogOptions
{
    public required string Title { get; init; }
    public required string Message { get; init; }
    public MessageDialogButtons Buttons { get; init; }
    public MessageDialogIcon Icon { get; init; }
    public string? OkLabel { get; init; }
    public string? CancelLabel { get; init; }
    public string? YesLabel { get; init; }
    public string? NoLabel { get; init; }

    internal void ValidateLabels()
    {
        Validate(OkLabel, Buttons is MessageDialogButtons.Ok or MessageDialogButtons.OkCancel, nameof(OkLabel));
        Validate(CancelLabel, Buttons is MessageDialogButtons.OkCancel or MessageDialogButtons.YesNoCancel, nameof(CancelLabel));
        Validate(YesLabel, Buttons is MessageDialogButtons.YesNo or MessageDialogButtons.YesNoCancel, nameof(YesLabel));
        Validate(NoLabel, Buttons is MessageDialogButtons.YesNo or MessageDialogButtons.YesNoCancel, nameof(NoLabel));
        static void Validate(string? label, bool present, string name)
        {
            if (label is not null && (!present || string.IsNullOrWhiteSpace(label) || label.Contains('\0')))
                throw new ArgumentException("A custom label must be nonblank text for a button present in the dialog.", name);
        }
    }
}
public enum MessageDialogResult { Ok, Cancel, Yes, No }

public enum NotificationSound { Default, Silent, Named }
public enum NotificationForegroundPresentation { Banner, Silent }

public sealed record NotificationOptions
{
    /// <summary>The caller's own registered identity. Never borrowed from another application.</summary>
    public required string ApplicationId { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public NotificationSound Sound { get; init; }
    /// <summary>Platform sound token. Named requires this value; other modes reject it.</summary>
    public string? SoundName { get; init; }
    /// <summary>Linux icon-theme name, mutually exclusive with Icon. Paths and URLs are not accepted.</summary>
    public string? IconName { get; init; }
    /// <summary>Owned Linux notification image, at most 256 by 256 RGBA pixels.</summary>
    public PixelBuffer? Icon { get; init; }
    /// <summary>macOS foreground presentation while NetWiv's notification delegate remains installed.
    /// Banner requests the normal banner and configured sound; Silent suppresses foreground presentation.
    /// After the last service releases the delegate, the host's delegate controls queued requests.
    /// Other platforms support only Banner.</summary>
    public NotificationForegroundPresentation ForegroundPresentation { get; init; }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ApplicationId);
        ArgumentNullException.ThrowIfNull(Title); ArgumentNullException.ThrowIfNull(Body);
        if (ApplicationId.Contains('\0') || Title.Contains('\0') || Body.Contains('\0'))
            throw new ArgumentException("Notification strings cannot contain NUL.");
        if (!Enum.IsDefined(Sound)) throw new ArgumentOutOfRangeException(nameof(Sound));
        if (!Enum.IsDefined(ForegroundPresentation)) throw new ArgumentOutOfRangeException(nameof(ForegroundPresentation));
        if (Sound == NotificationSound.Named) ValidateToken(SoundName, nameof(SoundName));
        else if (SoundName is not null) throw new ArgumentException("A sound name is only valid with Named sound.", nameof(SoundName));
        if (IconName is not null) ValidateToken(IconName, nameof(IconName));
        if (IconName is not null && Icon is not null) throw new ArgumentException("Choose a theme icon or an owned image, not both.");
        if (Icon is { Width: > 256 } or { Height: > 256 }) throw new ArgumentException("Notification icons cannot exceed 256 by 256 RGBA pixels.", nameof(Icon));
    }
    private static void ValidateToken(string? value, string name)
    {
        if (value is null || value.Length is < 1 or > 128 || value is "." or ".." ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
            throw new ArgumentException("A notification name must be a bounded ASCII token without paths or URLs.", name);
    }
}
/// <summary>Submission to the OS succeeded; this does not assert visible delivery or audible playback.</summary>
public sealed record NotificationReceipt(string Id);
public sealed record AppDirectories(string Config, string Data, string Cache, string Runtime, string Resources);
