using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IWindowMenuTarget
{
    void IWindowMenuTarget.ToggleFullscreen()
    {
        if (!_backend.Dispatcher.CheckAccess()) throw new InvalidOperationException("Window commands require the owning dispatcher.");
        ThrowIfClosed();
        SetFullscreenNative(!_fullscreen);
        QueueWindowEvent(WindowEventKind.GeometryChanged);
        QueueWindowEvent(WindowEventKind.StateChanged);
    }

    unsafe void IWindowMenuTarget.ExecuteEdit(EditCommand command)
    {
        if (!_backend.Dispatcher.CheckAccess()) throw new InvalidOperationException("Edit commands require the owning dispatcher.");
        var target = FindFocusView(_backend, NativeMethods.GetFocus());
        if (target is null || target.FocusOwner != this || !target.CanEnterBrowserFocus ||
            NativeMethods.GetAncestor(target.Handle, 2) != Handle) return;
        // Deliver the accelerator only to the focused controller, never the global input queue.
        var key = command switch
        {
            EditCommand.Undo => 'Z', EditCommand.Redo => 'Y', EditCommand.Cut => 'X',
            EditCommand.Copy => 'C', EditCommand.Paste => 'V', EditCommand.SelectAll => 'A',
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        foreach (string type in new[] { "rawKeyDown", "keyUp" })
        {
            var data = $$"""{"type":"{{type}}","modifiers":2,"key":"{{char.ToLowerInvariant(key)}}","code":"Key{{key}}","windowsVirtualKeyCode":{{(int)key}}}""";
            fixed (char* method = "Input.dispatchKeyEvent", parameters = data)
                NativeMethods.Check(target.CoreWebView.CallDevToolsProtocolMethod((nint)method, (nint)parameters, 0));
        }
    }

    private const uint NoActivate = 0x08000000;
    private bool _initialChildFocus;
    private WindowsWindow FocusOwner => _parent ?? this;
    private bool FocusableNative => (CurrentExtendedStyle & NoActivate) == 0;
    private uint InitialExtendedStyle => _parent is null && (!_options.Focusable || !_options.InitiallyFocused || !_options.Visible || !_options.Enabled)
        ? NoActivate : 0;

    private bool CanEnterBrowserFocus => !_closed && !_backend.IsStopping && !FocusOwner._closed
        && FocusOwner.FocusableNative && NativeMethods.IsWindowEnabled(FocusOwner.Handle)
        && NativeMethods.IsWindowVisible(Handle) && NativeMethods.IsWindowVisible(FocusOwner.Handle)
        && !NativeMethods.IsIconic(FocusOwner.Handle) && NativeMethods.GetForegroundWindow() == FocusOwner.Handle;

    private static WindowsWindow? FindFocusView(WindowsDesktopBackend backend, nint window)
    {
        for (int count = 0; window != 0 && count < 64; count++, window = NativeMethods.GetAncestor(window, 1))
            if (Windows.TryGetValue(window, out WindowsWindow? view))
                return ReferenceEquals(view._backend, backend) ? view : null;
        return null;
    }

    internal static bool RejectNativeFocus(WindowsDesktopBackend backend, nint target, nint previous, bool activating)
    {
        WindowsWindow? view = FindFocusView(backend, target);
        if (view is null) return false;
        // SetParent can notify focus before the managed ownership transaction commits.
        // Resolve the actual native root, rather than trusting the previous _parent.
        if (!Windows.TryGetValue(NativeMethods.GetAncestor(view.Handle, 2), out WindowsWindow? root)
            || !ReferenceEquals(root._backend, backend)) return true;
        if (view._closed || root._closed) return true;
        if (root.FocusableNative) return false;
        if (NativeMethods.GetForegroundWindow() != root.Handle) return true;
        // Retain input within the exact already-focused browser subtree; a sibling
        // child does not gain focus merely because its top-level window is active.
        return !activating && !ReferenceEquals(FindFocusView(backend, previous), view);
    }

    private void SetFocusableNative(bool focusable)
    {
        UiExecutionGuard execution = UiExecutionContext.Capture();
        uint style = CurrentExtendedStyle;
        uint updated = focusable ? style & ~NoActivate : style | NoActivate;
        if (updated == style) return;
        _nativeInputDepth++;
        try
        {
            nint previous = NativeMethods.SetWindowLongPtr(Handle, ExtendedStyleIndex, new nint(updated));
            if (previous == 0 && Marshal.GetLastPInvokeError() != 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            execution.Validate(); ThrowIfClosed();
            // A focus policy change must neither activate nor disable the window.
            NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, 0, 0, 0, 0, 0x0037));
            execution.Validate(); ThrowIfClosed();
        }
        finally { ExitNativeInput(); }
    }

    private void ValidateInitialFocusPolicy()
    {
        // Win32 has no nonactivating SW_SHOWMAXIMIZED equivalent. Do not activate then restore
        // another window, or label an ordinary manually sized window as OS-maximized.
        if (_parent is null && _options.State == WindowState.Maximized
            && (!_options.InitiallyFocused || !_options.Focusable || !_options.Enabled || !_options.Visible))
            throw new NotSupportedException("Windows cannot maximize a window without activation. Create it normally without focus, then explicitly activate and maximize it.");
        if (_parent is null && !_options.Visible && _options.State == WindowState.Minimized)
            throw new NotSupportedException("Create a hidden window normally, then explicitly show it minimized. Initial minimization requires native presentation.");
    }

    private void PresentInitial(UiExecutionGuard execution)
    {
        bool request = _parent is null ? _options.InitiallyFocused : _initialChildFocus;
        if (_parent is null && _options.State != WindowState.Normal)
            SetStateNative(_options.State, activate: _options.State == WindowState.Maximized);
        execution.Validate(); ThrowIfClosed();
        bool activate = _parent is null && request && _options.Focusable && _options.Enabled
            && _options.State != WindowState.Minimized;
        NativeMethods.ShowWindow(Handle, _options.Visible ? activate ? 5 : 8 : 0);
        execution.Validate(); ThrowIfClosed();
        if (_parent is null) SetFocusableNative(_options.Focusable);
        UpdateControllerVisibility(_options.Visible && !NativeMethods.IsIconic(Handle));
        execution.Validate(); ThrowIfClosed();
        if (request && _options.Visible && !NativeMethods.IsIconic(FocusOwner.Handle))
            FocusNative(activate: _parent is null, bestEffort: true);
        execution.Validate(); ThrowIfClosed();
    }

    private void FocusNative(bool activate, bool bestEffort, WebViewFocusDirection direction = WebViewFocusDirection.Programmatic)
    {
        UiExecutionGuard execution = UiExecutionContext.Capture();
        WindowsWindow owner = FocusOwner;
        void Validate()
        {
            execution.Validate(); ThrowIfClosed(); owner.ThrowIfClosed();
            if (!ReferenceEquals(owner, FocusOwner)) throw new OperationCanceledException("The WebView owner changed during focus acquisition.");
        }
        Validate();
        if (!owner.FocusableNative || !NativeMethods.IsWindowEnabled(owner.Handle)
            || !NativeMethods.IsWindowVisible(owner.Handle))
        {
            if (bestEffort) return;
            throw new InvalidOperationException("The window does not currently permit focus acquisition.");
        }
        _nativeInputDepth++;
        try
        {
            if (activate)
            {
                if (NativeMethods.IsIconic(owner.Handle)) NativeMethods.ShowWindow(owner.Handle, 9);
                Validate();
                if (NativeMethods.GetForegroundWindow() != owner.Handle && !NativeMethods.SetForegroundWindow(owner.Handle))
                {
                    if (bestEffort) return;
                    throw new InvalidOperationException("Windows denied foreground activation.");
                }
                Validate();
            }
            if (!CanEnterBrowserFocus)
            {
                if (bestEffort) return;
                throw new InvalidOperationException("Browser focus requires an active, visible, eligible parent.");
            }
            NativeMethods.SetFocus(Handle);
            Validate();
            if (!CanEnterBrowserFocus)
            {
                if (bestEffort) return;
                throw new InvalidOperationException("The window focus policy changed during acquisition.");
            }
            int result = _controller!.MoveFocus((int)direction);
            Validate();
            if (!bestEffort) NativeMethods.Check(result);
        }
        finally { ExitNativeInput(); }
    }
}
