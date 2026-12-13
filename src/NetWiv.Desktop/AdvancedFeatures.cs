namespace NetWiv.Desktop;

public enum CursorIcon
{
    Default, Pointer, Text, Crosshair, Move, Wait, Help, NotAllowed,
    ResizeHorizontal, ResizeVertical, ResizeNorthWestSouthEast, ResizeNorthEastSouthWest, Grab, Grabbing
}
public enum CursorGrabMode { None, Confined, Locked }
public enum ResizeEdge { Left, Top, Right, Bottom, TopLeft, TopRight, BottomLeft, BottomRight }
public enum UserAttentionKind { Informational, Critical }
public enum TaskbarProgressState { None, Normal, Indeterminate, Paused, Error }
public sealed record TaskbarProgress(TaskbarProgressState State, double Value = 0);
public enum WindowTitleBarStyle { Default, Hidden, Overlay }

[Flags]
public enum WindowInteractionCapabilities
{
    None = 0, CursorIcon = 1, CursorVisibility = 2, CursorPosition = 4, CursorGrab = 8,
    HitTest = 16, MoveDrag = 32, ResizeDrag = 64, Attention = 128, TaskbarProgress = 256,
    Badge = 512, Workspaces = 1024, TitleBar = 2048, Owner = 4096, CursorConfinementRequest = 8192
}

public interface IWindowInteractionHost
{
    WindowInteractionCapabilities Capabilities { get; }
    ValueTask SetCursorAsync(CursorIcon icon);
    ValueTask SetCursorVisibleAsync(bool visible);
    /// <summary>Position in physical pixels relative to the window client origin.</summary>
    ValueTask SetCursorPositionAsync(PhysicalPoint clientPosition);
    ValueTask SetCursorGrabAsync(CursorGrabMode mode);
    ValueTask SetHitTestVisibleAsync(bool visible);
    /// <summary>Requires a live native pointer gesture where the platform requires one.</summary>
    ValueTask BeginMoveDragAsync();
    ValueTask BeginResizeDragAsync(ResizeEdge edge);
    ValueTask SetAttentionAsync(UserAttentionKind kind, bool requested);
    ValueTask SetTaskbarProgressAsync(TaskbarProgress progress);
    ValueTask SetBadgeAsync(string? text);
    ValueTask SetVisibleOnAllWorkspacesAsync(bool visible);
    ValueTask SetTitleBarStyleAsync(WindowTitleBarStyle style);
    /// <summary>Sets the native transient/owner relationship. The backend rejects invalid or unsupported combinations.</summary>
    ValueTask SetOwnerAsync(IWindowHost? owner);
}

public readonly record struct RgbaColor(byte Red, byte Green, byte Blue, byte Alpha = 255);
[Flags]
public enum WebViewAppearanceCapabilities { None = 0, UserAgent = 1, BackgroundColor = 2 }
public interface IWebViewAppearanceHost
{
    WebViewAppearanceCapabilities Capabilities { get; }
    ValueTask SetUserAgentAsync(string? userAgent);
    ValueTask SetBackgroundColorAsync(RgbaColor color);
}

public enum WebViewPrintDialog { System, Browser }
[Flags]
public enum WebViewPrintCapabilities { None = 0, SystemDialog = 1, BrowserDialog = 2 }
public interface IWebViewPrintHost
{
    WebViewPrintCapabilities Capabilities { get; }
    /// <summary>Submits the native print-dialog request. This does not claim that the user printed the document.</summary>
    ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog);
}
