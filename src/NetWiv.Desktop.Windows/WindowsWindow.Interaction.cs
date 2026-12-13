using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IWindowInteractionHost
{
    private static WindowsWindow? CursorClipOwner;
    private bool _cursorConfigured;
    private nint _cursor;
    private WindowsCursor? _ownedCursor;
    private CursorIcon _cursorIcon;
    private bool _cursorVisible = true;
    private CursorGrabMode _cursorGrab;
    private bool _hitTestVisible = true;
    private bool _addedLayeredStyle;
    private WindowsWindow? _owner;
    private readonly HashSet<WindowsWindow> _ownedWindows = [];

    WindowInteractionCapabilities IWindowInteractionHost.Capabilities => (_composition is null ? WindowInteractionCapabilities.None : WindowInteractionCapabilities.CursorIcon | WindowInteractionCapabilities.CursorVisibility)
        | WindowInteractionCapabilities.CursorPosition | WindowInteractionCapabilities.CursorGrab
        | WindowInteractionCapabilities.HitTest | WindowInteractionCapabilities.MoveDrag | WindowInteractionCapabilities.ResizeDrag
        | WindowInteractionCapabilities.Attention | WindowInteractionCapabilities.TaskbarProgress | WindowInteractionCapabilities.Badge | WindowInteractionCapabilities.TitleBar | WindowInteractionCapabilities.Owner;

    public ValueTask SetCursorAsync(CursorIcon icon) => OnUi(() => ReplaceCursor(icon));

    private void ReplaceCursor(CursorIcon icon, uint? dpi = null)
    {
        RequireOwnedCursorSurface();
        WindowsCursor? owned = icon is CursorIcon.Grab or CursorIcon.Grabbing ? WindowsCursor.Create(icon, dpi ?? Dpi) : null;
        int resource = icon switch
        {
            CursorIcon.Default => 32512, CursorIcon.Pointer => 32649, CursorIcon.Text => 32513, CursorIcon.Crosshair => 32515,
            CursorIcon.Move => 32646, CursorIcon.Wait => 32514, CursorIcon.Help => 32651, CursorIcon.NotAllowed => 32648,
            CursorIcon.ResizeHorizontal => 32644, CursorIcon.ResizeVertical => 32645,
            CursorIcon.ResizeNorthWestSouthEast => 32642, CursorIcon.ResizeNorthEastSouthWest => 32643,
            CursorIcon.Grab or CursorIcon.Grabbing => 0,
            _ => throw new ArgumentOutOfRangeException(nameof(icon))
        };
        nint cursor = owned?.Value ?? NativeMethods.LoadCursor(0, new nint(resource));
        if (cursor == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        WindowsCursor? previous = _ownedCursor;
        bool replacingCurrent = previous is not null && WindowsCursor.Current == previous.Value;
        _cursor = cursor;
        _ownedCursor = owned;
        _cursorIcon = icon;
        _cursorConfigured = true;
        if (replacingCurrent || NativeMethods.GetForegroundWindow() == Handle) NativeMethods.SetCursor(_cursorVisible ? _cursor : 0);
        previous?.Dispose();
    }

    private void RefreshCursorForDpi(uint dpi)
    {
        if (_ownedCursor is { } owned && owned.Dpi != dpi) ReplaceCursor(_cursorIcon, dpi);
    }

    private void ReleaseOwnedCursor()
    {
        if (_ownedCursor is not { } owned) return;
        Exception? failure = null;
        if (WindowsCursor.Current == owned.Value)
        {
            nint arrow = NativeMethods.LoadCursor(0, new nint(32512));
            if (arrow == 0) failure = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            // A missing fallback must still deselect the owned handle before destruction.
            NativeMethods.SetCursor(arrow);
        }
        _ownedCursor = null; _cursor = 0; _cursorConfigured = false;
        owned.Dispose();
        if (failure is not null) throw failure;
    }

    private void RequireOwnedCursorSurface()
    {
        if (_composition is null) throw new NotSupportedException("Native cursor overrides require a composition-hosted WebView; a windowed WebView owns its browser-process cursor.");
    }

    private WindowsWindow? ConfiguredCursorOwner()
    {
        nint root = NativeMethods.GetAncestor(Handle, 2);
        return Windows.TryGetValue(root, out WindowsWindow? owner) && ReferenceEquals(owner._backend, _backend) && !owner._closed && owner._cursorConfigured ? owner : null;
    }

    private bool ApplyConfiguredCursor()
    {
        if (ConfiguredCursorOwner() is not { } owner) return false;
        NativeMethods.SetCursor(owner._cursorVisible ? owner._cursor : 0);
        return true;
    }

    public ValueTask SetCursorVisibleAsync(bool visible) => OnUi(() =>
    {
        RequireOwnedCursorSurface();
        _cursorVisible = visible;
        _cursorConfigured = true;
        if (_cursor == 0) _cursor = NativeMethods.LoadCursor(0, new nint(32512));
        if (NativeMethods.GetForegroundWindow() == Handle) NativeMethods.SetCursor(visible ? _cursor : 0);
    });

    public ValueTask SetCursorPositionAsync(PhysicalPoint clientPosition) => OnUi(() =>
    {
        var point = new Point { X = clientPosition.X, Y = clientPosition.Y };
        NativeMethods.Check(NativeMethods.ClientToScreen(Handle, ref point));
        NativeMethods.Check(NativeMethods.SetCursorPos(point.X, point.Y));
    });

    public ValueTask SetCursorGrabAsync(CursorGrabMode mode) => OnUi(() =>
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (mode == CursorGrabMode.None) { ReleaseCursorClip(); return; }
        if (NativeMethods.GetForegroundWindow() != Handle) throw new InvalidOperationException("Only the foreground window can confine the cursor.");
        if (CursorClipOwner is not null && !ReferenceEquals(CursorClipOwner, this)) throw new InvalidOperationException("Another NetWiv window owns the cursor confinement.");
        ApplyCursorClip(mode);
        CursorClipOwner = this;
        _cursorGrab = mode;
    });

    private unsafe void ApplyCursorClip(CursorGrabMode mode)
    {
        NativeMethods.Check(NativeMethods.GetClientRect(Handle, out Rect bounds));
        var origin = new Point();
        NativeMethods.Check(NativeMethods.ClientToScreen(Handle, ref origin));
        bounds.Left += origin.X; bounds.Top += origin.Y; bounds.Right += origin.X; bounds.Bottom += origin.Y;
        if (mode == CursorGrabMode.Locked)
        {
            NativeMethods.Check(NativeMethods.GetCursorPos(out Point point));
            point.X = Math.Clamp(point.X, bounds.Left, Math.Max(bounds.Left, bounds.Right - 1));
            point.Y = Math.Clamp(point.Y, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - 1));
            bounds = new Rect { Left = point.X, Top = point.Y, Right = checked(point.X + 1), Bottom = checked(point.Y + 1) };
        }
        NativeMethods.Check(NativeMethods.ClipCursor((nint)(&bounds)));
    }

    private void ReleaseCursorClip()
    {
        try { if (ReferenceEquals(CursorClipOwner, this)) NativeMethods.Check(NativeMethods.ClipCursor(0)); }
        finally
        {
            if (ReferenceEquals(CursorClipOwner, this)) CursorClipOwner = null;
            _cursorGrab = CursorGrabMode.None;
        }
    }

    private void SetExtendedStyle(uint style)
    {
        nint previous = NativeMethods.SetWindowLongPtr(Handle, ExtendedStyleIndex, new nint(style));
        if (previous == 0 && Marshal.GetLastPInvokeError() != 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, 0, 0, 0, 0, 0x0037));
    }

    public ValueTask SetHitTestVisibleAsync(bool visible) => OnUi(() =>
    {
        if (_hitTestVisible == visible) return;
        const uint transparent = 0x20, layered = 0x80000;
        uint style = CurrentExtendedStyle;
        if (!visible)
        {
            bool addedLayered = (style & layered) == 0;
            SetExtendedStyle(style | transparent | layered);
            try { NativeMethods.Check(NativeMethods.SetLayeredWindowAttributes(Handle, 0, 255, 2)); }
            catch { SetExtendedStyle(style); throw; }
            _addedLayeredStyle = addedLayered;
        }
        else SetExtendedStyle(style & ~transparent & (_addedLayeredStyle ? ~layered : uint.MaxValue));
        _hitTestVisible = visible;
    });

    public ValueTask BeginMoveDragAsync() => OnUi(() => BeginDrag(2));
    public ValueTask BeginResizeDragAsync(ResizeEdge edge) => OnUi(() => BeginDrag(edge switch
    {
        ResizeEdge.Left => 10, ResizeEdge.Right => 11, ResizeEdge.Top => 12, ResizeEdge.TopLeft => 13,
        ResizeEdge.TopRight => 14, ResizeEdge.Bottom => 15, ResizeEdge.BottomLeft => 16, ResizeEdge.BottomRight => 17,
        _ => throw new ArgumentOutOfRangeException(nameof(edge))
    }));
    private void BeginDrag(nuint hitTest)
    {
        if ((NativeMethods.GetAsyncKeyState(1) & 0x8000) == 0) throw new InvalidOperationException("Window dragging requires an active left-button gesture.");
        if (hitTest != 2 && (CurrentStyle & ThickFrame) == 0) throw new InvalidOperationException("The window cannot be resized.");
        NativeMethods.Check(NativeMethods.GetCursorPos(out Point point));
        NativeMethods.ReleaseCapture();
        NativeMethods.SendMessage(Handle, 0x00A1, hitTest, new nint(unchecked((int)((uint)(ushort)point.X | ((uint)(ushort)point.Y << 16)))));
    }

    public ValueTask SetAttentionAsync(UserAttentionKind kind, bool requested) => OnUi(() =>
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        var flash = new FlashWindowInfo { Size = (uint)Marshal.SizeOf<FlashWindowInfo>(), Window = Handle,
            Flags = !requested ? 0u : kind == UserAttentionKind.Critical ? 15u : 3u, Count = kind == UserAttentionKind.Critical ? uint.MaxValue : 3 };
        NativeMethods.FlashWindowEx(in flash); // Return value is the previous active state, not success.
    });

    public ValueTask SetTaskbarProgressAsync(TaskbarProgress progress) => OnUi(() =>
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!Enum.IsDefined(progress.State) || !double.IsFinite(progress.Value) || progress.Value is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(progress));
        WithTaskbar(taskbar =>
        {
            uint state = progress.State switch { TaskbarProgressState.Normal => 2, TaskbarProgressState.Indeterminate => 1, TaskbarProgressState.Error => 4, TaskbarProgressState.Paused => 8, _ => 0 };
            NativeMethods.Check(taskbar.SetProgressState(Handle, state));
            if (state is 2 or 4 or 8) NativeMethods.Check(taskbar.SetProgressValue(Handle, (ulong)Math.Round(progress.Value * 10000), 10000));
        });
    });

    private static void WithTaskbar(Action<ITaskbarList3> apply)
    {
        Guid clsid = new("56fdf344-fd6d-11d0-958a-006097c9a090"), iid = new("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf");
        NativeMethods.Check(NativeMethods.CreateTaskbar(in clsid, 0, 1, in iid, out ITaskbarList3 taskbar));
        try
        {
            NativeMethods.Check(taskbar.HrInit());
            apply(taskbar);
        }
        finally { Release(taskbar); }
    }

    public ValueTask SetBadgeAsync(string? text) => OnUi(() => WithTaskbar(taskbar =>
    {
        var icon = string.IsNullOrEmpty(text) ? 0 : WindowsBadge.Create(text);
        try { NativeMethods.Check(taskbar.SetOverlayIcon(Handle, icon, text)); }
        finally { if (icon != 0) WindowsBadge.DestroyIcon(icon); }
    }));
    public ValueTask SetVisibleOnAllWorkspacesAsync(bool visible) => throw new NotSupportedException("Windows has no supported public API to pin this window across virtual desktops.");
    public ValueTask SetTitleBarStyleAsync(WindowTitleBarStyle style) => OnUi(() =>
    {
        if (style == WindowTitleBarStyle.Overlay) throw new NotSupportedException("Windows title-bar overlay requires an application-owned non-client layout.");
        if (!Enum.IsDefined(style)) throw new ArgumentOutOfRangeException(nameof(style));
        SetDecorationsNative(style == WindowTitleBarStyle.Default);
        QueueWindowEvent(WindowEventKind.GeometryChanged);
    });
    public ValueTask SetOwnerAsync(IWindowHost? owner) => OnUi(() =>
    {
        WindowsWindow? target = owner as WindowsWindow;
        if (owner is not null && (target is null || !ReferenceEquals(target._backend, _backend) || target._parent is not null)) throw new ArgumentException("An owner must be a top-level window in the same Windows session.", nameof(owner));
        if (_parent is not null) throw new NotSupportedException("A child WebView cannot have a native top-level owner.");
        for (WindowsWindow? ancestor = target; ancestor is not null; ancestor = ancestor._owner)
            if (ReferenceEquals(ancestor, this)) throw new ArgumentException("Window ownership cannot contain a cycle.", nameof(owner));
        target?.ThrowIfClosed();
        nint previous = NativeMethods.SetWindowLongPtr(Handle, -8, target?.Handle ?? 0);
        if (previous == 0 && Marshal.GetLastPInvokeError() != 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        _owner?._ownedWindows.Remove(this);
        _owner = target;
        target?._ownedWindows.Add(this);
    });
}
