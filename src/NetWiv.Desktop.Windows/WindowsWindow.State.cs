using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IWindowFeaturesHost
{
    private const int StyleIndex = -16;
    private const int ExtendedStyleIndex = -20;
    private const uint Caption = 0x00C00000;
    private const uint SystemMenu = 0x00080000;
    private const uint ThickFrame = 0x00040000;
    private const uint MinimizeBox = 0x00020000;
    private const uint MaximizeBox = 0x00010000;
    private bool _fullscreen;
    private bool _overlayTitleBar;

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetricsForDpi(int index, uint dpi);

    private int OverlayHeight => _overlayTitleBar && (CurrentStyle & Caption) == Caption
        ? GetSystemMetricsForDpi(4, Dpi) : 0; // SM_CYCAPTION

    private unsafe nint OverlayClientArea(nuint wParam, nint lParam)
    {
        // NCCALCSIZE_PARAMS starts with the proposed RECT. Preserve Win32 resize
        // borders and menu layout, returning only the caption strip to the app.
        var bounds = (Rect*)lParam;
        int top = bounds->Top;
        int height = OverlayHeight;
        NativeMethods.DefWindowProc(Handle, 0x0083, wParam, lParam);
        bounds->Top = Math.Max(top, bounds->Top - height);
        return 0;
    }
    private WindowPlacement _normalPlacement;
    private uint _normalStyle;
    private double? _minimumWidth, _minimumHeight, _maximumWidth, _maximumHeight;
    private bool _stateEventsPending;
    private readonly Queue<WindowEvent> _windowEvents = [];
    private WindowEvent? _latestGeometry;
    private WindowEffect _effect;
    private WindowState _lastObservedState;

    private uint CurrentStyle => unchecked((uint)NativeMethods.GetWindowLongPtr(Handle, StyleIndex));
    private uint CurrentExtendedStyle => unchecked((uint)NativeMethods.GetWindowLongPtr(Handle, ExtendedStyleIndex));
    private uint Dpi => NativeMethods.GetDpiForWindow(Handle) is var dpi && dpi != 0 ? dpi : 96;
    private static int Pixels(double logical, uint dpi) => DpiCoordinates.ToPhysical(new LogicalSize(logical, 0), dpi / 96d).Width;

    private Rect OuterBoundsForClient(double width, double height)
    {
        var bounds = new Rect { Right = Pixels(width, Dpi), Bottom = Pixels(height, Dpi) };
        NativeMethods.Check(NativeMethods.AdjustWindowRectExForDpi(ref bounds, CurrentStyle, NativeMethods.GetMenu(Handle) != 0, CurrentExtendedStyle, Dpi));
        bounds.Top += OverlayHeight;
        return bounds;
    }

    private void ChangeStyle(uint style)
    {
        nint previous = NativeMethods.SetWindowLongPtr(Handle, StyleIndex, new nint(style));
        if (previous == 0 && Marshal.GetLastPInvokeError() != 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, 0, 0, 0, 0, 0x0037));
    }

    private void SetFullscreenNative(bool value, WindowState? restoreState = null)
    {
        if (_fullscreen == value) return;
        if (value)
        {
            var placement = new WindowPlacement { Length = (uint)Marshal.SizeOf<WindowPlacement>() };
            NativeMethods.Check(NativeMethods.GetWindowPlacement(Handle, ref placement));
            var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            NativeMethods.Check(NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromWindow(Handle, 2), ref monitor));
            uint originalStyle = CurrentStyle;
            try
            {
                ChangeStyle(originalStyle & ~(Caption | ThickFrame));
                NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, monitor.Monitor.Left, monitor.Monitor.Top,
                    monitor.Monitor.Right - monitor.Monitor.Left, monitor.Monitor.Bottom - monitor.Monitor.Top, 0x0034));
            }
            catch (Exception error)
            {
                try
                {
                    ChangeStyle(originalStyle);
                    // Rollback must obey the same acquisition policy as entry. Win32
                    // cannot restore maximized placement without an activating show.
                    if (!NativeMethods.IsWindowVisible(Handle)) placement.ShowCommand = 0;
                    else if (placement.ShowCommand == 3)
                    {
                        if (!FocusableNative || NativeMethods.GetForegroundWindow() != Handle)
                            throw new NotSupportedException("The failed fullscreen transition cannot restore maximized placement without activation.");
                    }
                    else placement.ShowCommand = placement.ShowCommand is 2 or 6 or 7 ? 7u : 4u;
                    NativeMethods.Check(NativeMethods.SetWindowPlacement(Handle, in placement));
                }
                catch (Exception rollback) { throw new AggregateException("Fullscreen entry and native placement rollback failed.", error, rollback); }
                throw;
            }
            _normalStyle = originalStyle;
            _normalPlacement = placement;
            _fullscreen = true;
        }
        else
        {
            WindowPlacement restore = _normalPlacement;
            if (restoreState is { } requested)
                restore.ShowCommand = requested switch { WindowState.Maximized => 3u, WindowState.Minimized => 7u, _ => 4u };
            if (!FocusableNative && restore.ShowCommand == 3)
                throw new NotSupportedException("Windows cannot restore a maximized window without activation.");
            if (!FocusableNative || !NativeMethods.IsWindowVisible(Handle))
                restore.ShowCommand = NativeMethods.IsWindowVisible(Handle) ? 4u : 0u;
            ChangeStyle(_normalStyle);
            NativeMethods.Check(NativeMethods.SetWindowPlacement(Handle, in restore));
            NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, 0, 0, 0, 0, 0x0037));
            _fullscreen = false;
            ClampClientSizeNative();
        }
    }

    private void SetDecorationsNative(bool value, bool overlay = false)
    {
        uint original = _fullscreen ? _normalStyle : CurrentStyle;
        uint style = value ? original | Caption : original & ~Caption;
        style = overlay ? style & ~SystemMenu : style | SystemMenu;
        bool previous = _overlayTitleBar;
        _overlayTitleBar = overlay;
        if (_fullscreen) { _normalStyle = style; return; }
        try { ChangeStyle(style); }
        catch
        {
            _overlayTitleBar = previous;
            ChangeStyle(original);
            throw;
        }
    }

    private void SetResizableNative(bool value)
    {
        uint style = _fullscreen ? _normalStyle : CurrentStyle;
        style = value ? style | ThickFrame | MaximizeBox : style & ~(ThickFrame | MaximizeBox);
        if (_fullscreen) _normalStyle = style; else ChangeStyle(style);
    }

    private void CenterNative()
    {
        var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        NativeMethods.Check(NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromWindow(Handle, 2), ref monitor));
        NativeMethods.Check(NativeMethods.GetWindowRect(Handle, out Rect window));
        int x = monitor.Work.Left + (monitor.Work.Right - monitor.Work.Left - (window.Right - window.Left)) / 2;
        int y = monitor.Work.Top + (monitor.Work.Bottom - monitor.Work.Top - (window.Bottom - window.Top)) / 2;
        NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, x, y, 0, 0, 0x0015));
    }

    private void ApplySizeConstraints(nint pointer)
    {
        if (_fullscreen) return;
        MinMaxInfo bounds = Marshal.PtrToStructure<MinMaxInfo>(pointer);
        if (_minimumWidth is { } minWidth) { Rect outer = OuterBoundsForClient(minWidth, 1); bounds.MinTrack.X = outer.Right - outer.Left; }
        if (_minimumHeight is { } minHeight) { Rect outer = OuterBoundsForClient(1, minHeight); bounds.MinTrack.Y = outer.Bottom - outer.Top; }
        if (_maximumWidth is { } maxWidth)
        {
            Rect outer = OuterBoundsForClient(maxWidth, 1);
            bounds.MaxTrack.X = outer.Right - outer.Left;
            bounds.MaxSize.X = Math.Min(bounds.MaxSize.X, bounds.MaxTrack.X);
        }
        if (_maximumHeight is { } maxHeight)
        {
            Rect outer = OuterBoundsForClient(1, maxHeight);
            bounds.MaxTrack.Y = outer.Bottom - outer.Top;
            bounds.MaxSize.Y = Math.Min(bounds.MaxSize.Y, bounds.MaxTrack.Y);
        }
        Marshal.StructureToPtr(bounds, pointer, false);
    }

    private void SetBackdropNative(int backdrop)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) throw new PlatformNotSupportedException("System backdrops require Windows 11 build 22621 or later.");
        ICoreWebView2Controller2 controller = _controller as ICoreWebView2Controller2
            ?? throw new NotSupportedException("The WebView2 runtime does not support transparent backgrounds.");
        NativeMethods.Check(NativeMethods.DwmSetWindowAttribute(Handle, 38, in backdrop, sizeof(int)));
        var margins = backdrop == 1 ? default : new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        NativeMethods.Check(NativeMethods.DwmExtendFrameIntoClientArea(Handle, in margins));
        NativeMethods.Check(controller.SetDefaultBackgroundColor(new WebViewColor { A = backdrop == 1 ? (byte)255 : (byte)0, R = 255, G = 255, B = 255 }));
    }

    WindowCapabilities IWindowFeaturesHost.Capabilities => WindowCapabilities.Position | WindowCapabilities.Minimize | WindowCapabilities.Maximize
        | WindowCapabilities.Fullscreen | WindowCapabilities.SizeConstraints | WindowCapabilities.Decorations | WindowCapabilities.Resizable
        | WindowCapabilities.AlwaysOnTop | WindowCapabilities.Enabled | WindowCapabilities.Visibility | WindowCapabilities.Focus | WindowCapabilities.Focusable
        | (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621) && _controller is ICoreWebView2Controller2 ? WindowCapabilities.Effects : WindowCapabilities.None);

    ValueTask<WindowSnapshot> IWindowFeaturesHost.GetSnapshotAsync() => _backend.Dispatcher.InvokeAsync(() => { ThrowIfClosed(); return SnapshotNative(); });
    public ValueTask SetPositionAsync(PhysicalPoint position) => OnUi(() => NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, position.X, position.Y, 0, 0, 0x0015)));
    public ValueTask SetVisibleAsync(bool visible) => OnUi(() =>
    {
        NativeMethods.ShowWindow(Handle, visible ? FocusOwner.FocusableNative ? 5 : 8 : 0);
        UpdateControllerVisibility(visible && !NativeMethods.IsIconic(Handle));
        QueueWindowEvent(WindowEventKind.VisibilityChanged);
    });
    public ValueTask SetStateAsync(WindowState state) => OnUi(() => SetStateNative(state));
    public ValueTask SetFocusableAsync(bool focusable) => OnUi(() => SetFocusableNative(focusable));
    public ValueTask SetDecorationsAsync(bool decorated) => OnUi(() => { SetDecorationsNative(decorated); QueueWindowEvent(WindowEventKind.GeometryChanged); });
    public ValueTask SetResizableAsync(bool resizable) => OnUi(() => { SetResizableNative(resizable); QueueWindowEvent(WindowEventKind.GeometryChanged); });
    public ValueTask SetAlwaysOnTopAsync(bool value) => OnUi(() => NativeMethods.Check(NativeMethods.SetWindowPos(Handle, new nint(value ? -1 : -2), 0, 0, 0, 0, 0x0013)));
    public ValueTask SetEnabledAsync(bool enabled) => OnUi(() => { NativeMethods.EnableWindow(Handle, enabled); if (NativeMethods.IsWindowEnabled(Handle) != enabled) throw new InvalidOperationException("Windows did not change the window's enabled state."); });
    public ValueTask CenterAsync() => OnUi(CenterNative);
    public ValueTask SetEffectsAsync(WindowEffect effect) => OnUi(() => SetEffectNative(effect));
    public ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints) => OnUi(() => SetConstraintsNative(constraints));
    public ValueTask SetClientSizeAsync(LogicalSize size) => OnUi(() =>
    {
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        Rect bounds = OuterBoundsForClient(Math.Clamp(size.Width, _minimumWidth ?? 1, _maximumWidth ?? int.MaxValue), Math.Clamp(size.Height, _minimumHeight ?? 1, _maximumHeight ?? int.MaxValue));
        NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, 0, 0, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x0016));
    });

    private WindowSnapshot SnapshotNative()
    {
        NativeMethods.Check(NativeMethods.GetWindowRect(Handle, out Rect outer));
        NativeMethods.Check(NativeMethods.GetClientRect(Handle, out Rect client));
        double scale = Dpi / 96d;
        uint style = CurrentStyle;
        return new WindowSnapshot(new PhysicalPoint(outer.Left, outer.Top),
            new LogicalSize((outer.Right - outer.Left) / scale, (outer.Bottom - outer.Top) / scale),
            new LogicalSize((client.Right - client.Left) / scale, (client.Bottom - client.Top) / scale), scale,
            _fullscreen ? WindowState.Fullscreen : NativeMethods.IsIconic(Handle) ? WindowState.Minimized : NativeMethods.IsZoomed(Handle) ? WindowState.Maximized : WindowState.Normal,
            NativeMethods.IsWindowVisible(Handle), NativeMethods.GetForegroundWindow() == Handle, (style & Caption) != 0,
            (style & ThickFrame) != 0, (CurrentExtendedStyle & 8) != 0, NativeMethods.IsWindowEnabled(Handle))
            { Focusable = FocusableNative };
    }

    private void SetStateNative(WindowState state, bool activate = true)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        if (state == WindowState.Maximized && (!activate || !FocusableNative))
            throw new NotSupportedException("Windows cannot maximize a window without activation. Permit focus acquisition and explicitly activate the window first.");
        if (state == WindowState.Fullscreen) SetFullscreenNative(true);
        else
        {
            SetFullscreenNative(false, state);
            bool acquire = activate && FocusableNative;
            NativeMethods.ShowWindow(Handle, state switch { WindowState.Minimized => acquire ? 6 : 7, WindowState.Maximized => 3, _ => acquire ? 1 : 4 });
        }
        // Replace geometry captured midway through a native state/style transition.
        QueueWindowEvent(WindowEventKind.GeometryChanged);
        QueueWindowEvent(WindowEventKind.StateChanged);
    }

    private void SetEffectNative(WindowEffect effect)
    {
        if (effect == WindowEffect.Blur) throw new NotSupportedException("The legacy Windows blur API does not provide a supported blur effect on current Windows versions. Select Mica or Acrylic.");
        if (!Enum.IsDefined(effect)) throw new ArgumentOutOfRangeException(nameof(effect));
        if (effect == WindowEffect.None && _effect == WindowEffect.None) return;
        SetBackdropNative(effect switch { WindowEffect.Mica => 2, WindowEffect.Acrylic => 3, _ => 1 });
        _effect = effect;
    }

    private void SetConstraintsNative(WindowSizeConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        static bool Valid(LogicalSize value) => double.IsFinite(value.Width) && double.IsFinite(value.Height) && value.Width > 0 && value.Height > 0;
        if (constraints.Minimum is { } minimum && !Valid(minimum) || constraints.Maximum is { } maximum && !Valid(maximum)) throw new ArgumentOutOfRangeException(nameof(constraints));
        if (constraints.Minimum is { } min && constraints.Maximum is { } max && (min.Width > max.Width || min.Height > max.Height)) throw new ArgumentException("Minimum size cannot exceed maximum size.", nameof(constraints));
        _minimumWidth = constraints.Minimum?.Width; _minimumHeight = constraints.Minimum?.Height;
        _maximumWidth = constraints.Maximum?.Width; _maximumHeight = constraints.Maximum?.Height;
        if (_fullscreen) return;
        ClampClientSizeNative();
    }

    private void ClampClientSizeNative()
    {
        NativeMethods.Check(NativeMethods.GetClientRect(Handle, out Rect client));
        double width = Math.Clamp((client.Right - client.Left) * 96d / Dpi, _minimumWidth ?? 1, _maximumWidth ?? int.MaxValue);
        double height = Math.Clamp((client.Bottom - client.Top) * 96d / Dpi, _minimumHeight ?? 1, _maximumHeight ?? int.MaxValue);
        Rect outer = OuterBoundsForClient(width, height);
        NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, 0, 0, outer.Right - outer.Left, outer.Bottom - outer.Top, 0x0016));
    }

    private void InitializeWindowNative()
    {
        if (!_options.Decorated) SetDecorationsNative(false);
        if (!_options.Resizable) SetResizableNative(false);
        if (_options.Position is { } point) NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, point.X, point.Y, 0, 0, 0x0015));
        Rect initial = OuterBoundsForClient(_options.Width, _options.Height);
        NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, 0, 0, initial.Right - initial.Left, initial.Bottom - initial.Top, 0x0016));
        if (_options.SizeConstraints is { } constraints) SetConstraintsNative(constraints);
        if (_options.AlwaysOnTop) NativeMethods.Check(NativeMethods.SetWindowPos(Handle, new nint(-1), 0, 0, 0, 0, 0x0013));
        if (!_options.Enabled) NativeMethods.EnableWindow(Handle, false);
    }

    private void QueueWindowEvent(WindowEventKind kind)
    {
        if (_closed || _parent is not null || _callbacks.WindowChanged is null) return;
        var captured = new WindowEvent(kind, SnapshotNative());
        if (kind == WindowEventKind.GeometryChanged) _latestGeometry = captured; else _windowEvents.Enqueue(captured);
        if (_stateEventsPending) return;
        _stateEventsPending = true;
        _backend.Dispatcher.PostSystem(() =>
        {
            _stateEventsPending = false;
            WindowEvent[] events = _windowEvents.ToArray();
            _windowEvents.Clear();
            WindowEvent? geometry = _latestGeometry;
            _latestGeometry = null;
            if (_closed) return;
            foreach (WindowEvent changed in events) _callbacks.WindowChanged?.Invoke(changed);
            if (geometry is not null) _callbacks.WindowChanged?.Invoke(geometry);
        });
    }

    private void ObserveStateChange()
    {
        WindowState state = _fullscreen ? WindowState.Fullscreen : NativeMethods.IsIconic(Handle) ? WindowState.Minimized
            : NativeMethods.IsZoomed(Handle) ? WindowState.Maximized : WindowState.Normal;
        if (state == _lastObservedState) return;
        _lastObservedState = state;
        QueueWindowEvent(WindowEventKind.StateChanged);
    }
}
