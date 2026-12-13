using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop.Services;

namespace NetWiv.Desktop.Bindings;

/// <summary>Trusted configuration. Registration alone never authorizes a guest endpoint.</summary>
public sealed record DesktopBindingOptions
{
    public string ApplicationName { get; init; } = "NetWiv";
    public string ApplicationVersion { get; init; } = "1.0.0";
    /// <summary>Trusted application identity for app-scoped known-directory queries.</summary>
    public string? ApplicationId { get; init; }
    /// <summary>Exact source-window to target-window grants, copied when bindings are constructed.</summary>
    public IReadOnlyDictionary<string, IReadOnlyCollection<string>> WindowAccess { get; init; }
        = new Dictionary<string, IReadOnlyCollection<string>>();
    /// <summary>May emit app-scoped events to their own window and explicitly allowed WindowAccess recipients.</summary>
    public IReadOnlyCollection<string> ApplicationEventSources { get; init; } = [];
    /// <summary>Only these configured application directories can be queried by guests.</summary>
    public AppDirectories? Directories { get; init; }
    /// <summary>Stable absolute base for guest path resolution. Defaults to the application's executable directory.</summary>
    public string PathBaseDirectory { get; init; } = AppContext.BaseDirectory;
    /// <summary>Only these source windows may attach a document-owned application menu.</summary>
    public IReadOnlyCollection<string> ApplicationMenuSources { get; init; } = [];
    /// <summary>Creates an independently owned service for native guest operations and resources.</summary>
    public Func<IUiDispatcher, IDesktopServices>? CreateServices { get; init; }
    /// <summary>Trusted restart target. Guests cannot supply executable paths or process arguments.</summary>
    public DesktopRestartPlan? RestartPlan { get; init; }
    /// <summary>Trusted browser configuration for guest-created windows and child views. Guests may override only the URL.</summary>
    public WebViewOptions CreationWebView { get; init; } = new();
}

public sealed record EmptyRequest;
public sealed record DesktopAppInfo(string Name, string Version, string WindowId);
public sealed record DesktopEnvironmentInfo(int Capabilities, bool CanRestart);
public sealed record MonitorPointRequest(PhysicalPoint Point);
public sealed record WindowTarget(string? WindowId = null);
public sealed record WindowCreateRequest(string WindowId, string Title = "NetWiv", int Width = 1000, int Height = 700,
    string? Url = null, bool Visible = true, bool InitiallyFocused = true, bool Focusable = true);
public sealed record CreatedWindow(string WindowId, string WebViewId);
public sealed record WebViewTarget(string? WindowId = null, string? WebViewId = null);
public sealed record WebViewIdentity(string WebViewId, string WindowId, bool IsPrimary);
public sealed record WebViewCreateRequest(string WebViewId, LogicalRect Bounds, string? Url = null, string? WindowId = null,
    bool InitiallyFocused = false);
public sealed record WebViewBoundsRequest(LogicalRect Bounds, string? WindowId = null, string? WebViewId = null);
public sealed record WebViewFlagRequest(bool Value, string? WindowId = null, string? WebViewId = null);
public sealed record WebViewReparentRequest(string DestinationWindowId, LogicalRect Bounds, string? WindowId = null, string? WebViewId = null);
public sealed record WindowTitleRequest(string Title, string? WindowId = null);
public sealed record WindowSizeRequest(int Width, int Height, string? WindowId = null);
public sealed record WindowClientSizeRequest(LogicalSize Size, string? WindowId = null);
public sealed record WindowPositionRequest(PhysicalPoint Position, string? WindowId = null);
public sealed record WindowStateRequest(WindowState State, string? WindowId = null);
public sealed record WindowFlagRequest(bool Value, string? WindowId = null);
public sealed record WindowConstraintsRequest(WindowSizeConstraints Constraints, string? WindowId = null);
public sealed record WindowEffectRequest(WindowEffect Effect, string? WindowId = null);
public sealed record WindowCursorRequest(CursorIcon Icon, string? WindowId = null);
public sealed record WindowCursorGrabRequest(CursorGrabMode Mode, string? WindowId = null);
public sealed record WindowResizeDragRequest(ResizeEdge Edge, string? WindowId = null);
public sealed record WindowAttentionRequest(UserAttentionKind Kind, bool Requested, string? WindowId = null);
public sealed record WindowProgressRequest(TaskbarProgress Progress, string? WindowId = null);
public sealed record WindowBadgeRequest(string? Text, string? WindowId = null);
public sealed record WindowTitleBarRequest(WindowTitleBarStyle Style, string? WindowId = null);
public sealed record WindowOwnerRequest(string? OwnerWindowId, string? WindowId = null);
public sealed record DesktopWindowInfo(int Capabilities, WindowSnapshot Snapshot);
public sealed record WebViewInfo(int Capabilities, WebViewSnapshot Snapshot);
public sealed record WebViewNavigationRequest(string Url, string? WindowId = null, string? WebViewId = null);
public sealed record WebViewZoomRequest(double Factor, string? WindowId = null, string? WebViewId = null);
public sealed record BrowsingDataRequest(BrowsingDataKinds Kinds, string? WindowId = null, string? WebViewId = null);
public sealed record WebViewUserAgentRequest(string? UserAgent, string? WindowId = null, string? WebViewId = null);
public sealed record GuestColor(byte Red, byte Green, byte Blue, byte Alpha = 255);
public sealed record WebViewBackgroundRequest(GuestColor Color, string? WindowId = null, string? WebViewId = null);
public sealed record WebViewPrintRequest(WebViewPrintDialog Dialog = WebViewPrintDialog.System, string? WindowId = null, string? WebViewId = null);
public sealed record WebViewPresentationInfo(int Appearance, int Printing);
public sealed record ResourceRequest(string Token);
public sealed record ResourceToken(string Token);
public sealed record ImageCreateRequest(int Width, int Height, byte[] Rgba);
public sealed record ImageDecodeRequest(byte[] Encoded);
public sealed record ImageInfo(string Token, int Width, int Height);
public sealed record PathRequest(string Directory);
public sealed record KnownDirectoryRequest(DesktopFolder Directory);
public sealed record GuestMessageDialogRequest(MessageDialogOptions Options, string? WindowId = null);
public sealed record GuestFileDialogRequest(FileDialogOptions Options, string? WindowId = null);
public sealed record PathResult(string Path);
public sealed record PathValueRequest(string Path);
public sealed record PathSegmentsRequest(string[] Paths);
public sealed record PathRelativeRequest(string From, string To);
public sealed record PathBasenameRequest(string Path, string? Suffix = null);
public sealed record PathSeparators(string Directory, string List);
public enum EventTargetKind { App, Window, WebView }
public sealed record EventTarget
{
    public required EventTargetKind Kind { get; init; }
    public string? WindowId { get; init; }
    public string? WebViewId { get; init; }
}
public sealed record EventListenRequest(string Name, EventTargetKind Scope = EventTargetKind.Window, bool Once = false);
public sealed record EventEmitRequest(string Name, JsonElement Payload, EventTarget? Target = null);
public sealed record EventDispatchResult(int Delivered);
public sealed record DesktopGuestEvent(string Name, JsonElement Payload, EventTarget Target);
public enum EventFrameKind { Ready, Event }
public sealed record EventStreamFrame(EventFrameKind Kind, DesktopGuestEvent? Event = null);
public sealed record MenuShortcutSpec(ShortcutKey Key, ShortcutModifiers Modifiers);
public sealed record GuestAboutMetadata
{
    public string? Name { get; init; }
    public string? Version { get; init; }
    public string? ShortVersion { get; init; }
    // The generated setter preserves the omitted empty default; shared metadata copies this read-only.
    public string[] Authors { get; set; } = [];
    public string? Comments { get; init; }
    public string? Copyright { get; init; }
    public string? License { get; init; }
    public string? Website { get; init; }
    public string? WebsiteLabel { get; init; }
    public string? Credits { get; init; }
    public string? IconToken { get; init; }
}
public sealed record MenuItemSpec([property: JsonRequired] string Id, string Text = "", bool Enabled = true,
    bool Checked = false, bool Separator = false, MenuShortcutSpec? Shortcut = null, string? ImageToken = null,
    MenuItemSpec[]? Children = null, MenuAction Action = MenuAction.None, GuestAboutMetadata? About = null, bool CheckOnActivate = false);
public sealed record MenuCreateRequest(MenuItemSpec[] Items);
public sealed record MenuSetItemsRequest(string Token, MenuItemSpec[] Items, string? ParentId = null);
public sealed record MenuInsertRequest(string Token, int Index, MenuItemSpec[] Items, string? ParentId = null);
public sealed record MenuRemoveRequest(string Token, string ItemId);
public sealed record MenuReorderRequest(string Token, string[] ItemIds, string? ParentId = null);
public sealed record TraySetMenuRequest(string Token, MenuItemSpec[]? Items);
public sealed record MenuAttachRequest(string Token, string? WindowId = null);
public sealed record MenuUpdateRequest(string Token, string ItemId, string Text, bool Enabled = true,
    bool Checked = false, MenuShortcutSpec? Shortcut = null, string? ImageToken = null, MenuAction Action = MenuAction.None, GuestAboutMetadata? About = null, bool CheckOnActivate = false);
public sealed record MenuActivation(string ItemId);
public sealed record TrayCreateRequest(string Tooltip, string? ImageToken = null, MenuItemSpec[]? Menu = null,
    TrayMenuPolicy MenuPolicy = TrayMenuPolicy.ContextOnly);
public sealed record TrayUpdateRequest(string Token, string Tooltip);
public sealed record TrayVisibilityRequest(string Token, bool Visible);
public sealed record TrayImageRequest(string Token, string ImageToken);
public sealed record TrayEvent(TrayActivation Activation);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(EmptyRequest))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(ClipboardTextRequest))]
[JsonSerializable(typeof(GuestNotificationRequest))]
[JsonSerializable(typeof(NotificationReceipt))]
[JsonSerializable(typeof(ShortcutRegisterRequest))]
[JsonSerializable(typeof(GuestShortcutEvent))]
[JsonSerializable(typeof(MenuPopupRequest))]
[JsonSerializable(typeof(MenuCapabilityInfo))]
[JsonSerializable(typeof(TrayMenuAttachedRequest))]
[JsonSerializable(typeof(TrayMenuPolicyRequest))]
[JsonSerializable(typeof(TrayInteractionCapabilities))]
[JsonSerializable(typeof(TrayPointerEvent))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(DesktopAppInfo))]
[JsonSerializable(typeof(DesktopEnvironmentInfo))]
[JsonSerializable(typeof(DesktopMonitor[]))]
[JsonSerializable(typeof(DesktopMonitor))]
[JsonSerializable(typeof(MonitorPointRequest))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(TrayRectangle))]
[JsonSerializable(typeof(WindowTarget))]
[JsonSerializable(typeof(WindowCreateRequest))]
[JsonSerializable(typeof(CreatedWindow))]
[JsonSerializable(typeof(WebViewTarget))]
[JsonSerializable(typeof(WebViewIdentity))]
[JsonSerializable(typeof(WebViewIdentity[]))]
[JsonSerializable(typeof(WebViewCreateRequest))]
[JsonSerializable(typeof(WebViewBoundsRequest))]
[JsonSerializable(typeof(WebViewFlagRequest))]
[JsonSerializable(typeof(WebViewReparentRequest))]
[JsonSerializable(typeof(WindowTitleRequest))]
[JsonSerializable(typeof(WindowSizeRequest))]
[JsonSerializable(typeof(WindowClientSizeRequest))]
[JsonSerializable(typeof(WindowPositionRequest))]
[JsonSerializable(typeof(WindowStateRequest))]
[JsonSerializable(typeof(WindowFlagRequest))]
[JsonSerializable(typeof(WindowConstraintsRequest))]
[JsonSerializable(typeof(WindowEffectRequest))]
[JsonSerializable(typeof(WindowCursorRequest))]
[JsonSerializable(typeof(WindowCursorGrabRequest))]
[JsonSerializable(typeof(WindowResizeDragRequest))]
[JsonSerializable(typeof(WindowAttentionRequest))]
[JsonSerializable(typeof(WindowProgressRequest))]
[JsonSerializable(typeof(WindowBadgeRequest))]
[JsonSerializable(typeof(WindowTitleBarRequest))]
[JsonSerializable(typeof(WindowOwnerRequest))]
[JsonSerializable(typeof(DesktopWindowInfo))]
[JsonSerializable(typeof(WebViewInfo))]
[JsonSerializable(typeof(WebViewNavigationRequest))]
[JsonSerializable(typeof(WebViewZoomRequest))]
[JsonSerializable(typeof(BrowsingDataRequest))]
[JsonSerializable(typeof(WebViewUserAgentRequest))]
[JsonSerializable(typeof(WebViewBackgroundRequest))]
[JsonSerializable(typeof(WebViewPrintRequest))]
[JsonSerializable(typeof(WebViewPresentationInfo))]
[JsonSerializable(typeof(ResourceRequest))]
[JsonSerializable(typeof(ResourceToken))]
[JsonSerializable(typeof(ImageCreateRequest))]
[JsonSerializable(typeof(ImageDecodeRequest))]
[JsonSerializable(typeof(DesktopServiceCapabilities))]
[JsonSerializable(typeof(ImageInfo))]
[JsonSerializable(typeof(PathRequest))]
[JsonSerializable(typeof(KnownDirectoryRequest))]
[JsonSerializable(typeof(GuestMessageDialogRequest))]
[JsonSerializable(typeof(GuestFileDialogRequest))]
[JsonSerializable(typeof(MessageDialogResult))]
[JsonSerializable(typeof(FileDialogResult))]
[JsonSerializable(typeof(PathResult))]
[JsonSerializable(typeof(PathValueRequest))]
[JsonSerializable(typeof(PathSegmentsRequest))]
[JsonSerializable(typeof(PathRelativeRequest))]
[JsonSerializable(typeof(PathBasenameRequest))]
[JsonSerializable(typeof(PathSeparators))]
[JsonSerializable(typeof(EventListenRequest))]
[JsonSerializable(typeof(EventEmitRequest))]
[JsonSerializable(typeof(EventDispatchResult))]
[JsonSerializable(typeof(DesktopGuestEvent))]
[JsonSerializable(typeof(EventStreamFrame))]
[JsonSerializable(typeof(WindowEvent))]
[JsonSerializable(typeof(MenuCreateRequest))]
[JsonSerializable(typeof(MenuSetItemsRequest))]
[JsonSerializable(typeof(MenuInsertRequest))]
[JsonSerializable(typeof(MenuRemoveRequest))]
[JsonSerializable(typeof(MenuReorderRequest))]
[JsonSerializable(typeof(TraySetMenuRequest))]
[JsonSerializable(typeof(MenuAttachRequest))]
[JsonSerializable(typeof(MenuUpdateRequest))]
[JsonSerializable(typeof(MenuActivation))]
[JsonSerializable(typeof(TrayCreateRequest))]
[JsonSerializable(typeof(TrayUpdateRequest))]
[JsonSerializable(typeof(TrayVisibilityRequest))]
[JsonSerializable(typeof(TrayImageRequest))]
[JsonSerializable(typeof(TrayEvent))]
internal sealed partial class DesktopBindingJson : JsonSerializerContext;
