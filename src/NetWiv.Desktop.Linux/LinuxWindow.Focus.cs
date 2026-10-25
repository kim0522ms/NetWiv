using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow
{
    private bool _focusAdmissionSuspended, _initialFocusAllowed;
    private LinuxWindow FocusOwner => _parent ?? this;
    private bool FocusEligible
    {
        get
        {
            var native = FeatureNative.gtk_widget_get_window(_window);
            return !FocusOwner._closed && native != 0 && FocusNative.gtk_window_get_accept_focus(_window) != 0
                && FeatureNative.gtk_widget_get_sensitive(_window) != 0 && FeatureNative.gtk_widget_get_visible(_window) != 0
                && (FeatureNative.gdk_window_get_state(native) & 2) == 0;
        }
    }
    private bool CanAcquireBrowserFocus => !_closed && !_focusAdmissionSuspended && _owner.Dispatcher.IsAdmissionOpen
        && FeatureNative.gtk_widget_get_visible(_view) != 0 && FocusEligible
        && (_initialFocusAllowed || FeatureNative.gtk_window_is_active(_window) != 0);

    private void InitializeFocusPolicy(WindowOptions options)
    {
        if (!_owner.SupportsWindowFocusPolicy)
        {
            if (_parent is null && (!options.Focusable || !options.InitiallyFocused))
                throw new NotSupportedException("Window focus policy is supported only on X11.");
            return;
        }
        _initialFocusAllowed = _parent is null && options.InitiallyFocused && options.Focusable && options.Enabled
            && options.Visible && options.State != WindowState.Minimized;
        _focusAdmissionSuspended = !_initialFocusAllowed;
        if (_parent is null)
        {
            FocusNative.gtk_window_set_accept_focus(_window, options.Focusable ? 1 : 0);
            FocusNative.gtk_window_set_focus_on_map(_window, _initialFocusAllowed ? 1 : 0);
        }
    }
    private unsafe void InitializeFocusGuard()
    {
        if (_owner.SupportsWindowFocusPolicy)
            Signal(_view, "grab-focus", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&BrowserGrabFocus);
    }
    private void CompleteInitialFocus(bool childInitiallyFocused, UiExecutionGuard execution)
    {
        if (!_owner.SupportsWindowFocusPolicy) return;
        // gtk_window_show performs automatic browser entry after mapping. Keep the guard
        // through the entire show call, and consume the initial request even when hidden.
        var initial = _initialFocusAllowed;
        _initialFocusAllowed = false;
        _focusAdmissionSuspended = false;
        if (_parent is null)
        {
            FocusNative.gtk_window_set_focus_on_map(_window, 0);
            // Resetting focus-on-map sets X11 user-time to zero. Make the one-time
            // eligible activation request explicitly, rather than depending on a WM race.
            if (initial && FocusEligible) PresentX11(execution);
        }
        else if (childInitiallyFocused && CanAcquireBrowserFocus)
        {
            execution.Validate(); EnsureLive(); FocusOwner.EnsureLive();
            InputNative.gtk_widget_grab_focus(_view);
        }
    }
    public ValueTask SetFocusableAsync(bool focusable) => Mutate(() =>
    {
        if (!_owner.SupportsWindowFocusPolicy) throw new NotSupportedException("Window focus policy is supported only on X11.");
        FocusNative.gtk_window_set_accept_focus(_window, focusable ? 1 : 0);
    });
    private void FocusWindow()
    {
        if (_owner.SupportsWindowFocusPolicy && !FocusEligible)
            throw new InvalidOperationException("The window does not currently permit focus acquisition.");
        if (_owner.SupportsWindowFocusPolicy) PresentX11(UiExecutionContext.Capture());
        else Native.gtk_window_present(_window);
    }
    private void PresentX11(UiExecutionGuard execution)
    {
        var owner = FocusOwner;
        var window = _window;
        var native = Native.g_object_ref(FeatureNative.gtk_widget_get_window(window));
        try
        {
            // This round trip requires property events; never call it without the mask.
            const int propertyChange = 1 << 16;
            var events = FocusNative.gdk_window_get_events(native);
            if ((events & propertyChange) == 0) FocusNative.gdk_window_set_events(native, events | propertyChange);
            var time = FocusNative.gdk_x11_get_server_time(native);
            execution.Validate(); EnsureLive(); owner.EnsureLive();
            if (!_owner.Dispatcher.IsAdmissionOpen || !ReferenceEquals(owner, FocusOwner) || window != _window
                || native != FeatureNative.gtk_widget_get_window(window) || !FocusEligible)
                throw new OperationCanceledException("The focus owner changed during activation.");
            FocusNative.gtk_window_present_with_time(window, time);
        }
        finally { Native.g_object_unref(native); }
    }
    private void FocusBrowser()
    {
        if (_owner.SupportsWindowFocusPolicy && !CanAcquireBrowserFocus)
            throw new InvalidOperationException("Browser focus requires an active, visible, eligible parent.");
        InputNative.gtk_widget_grab_focus(_view);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void BrowserGrabFocus(nint widget, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        if (!host.CanAcquireBrowserFocus) FocusNative.g_signal_stop_emission_by_name(widget, "grab-focus");
    }
}

internal static partial class FocusNative
{
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_window_set_accept_focus(nint window, int value);
    [LibraryImport("libgtk-3.so.0")] internal static partial int gtk_window_get_accept_focus(nint window);
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_window_set_focus_on_map(nint window, int value);
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_window_present_with_time(nint window, uint time);
    [LibraryImport("libgdk-3.so.0")] internal static partial uint gdk_x11_get_server_time(nint window);
    [LibraryImport("libgdk-3.so.0")] internal static partial int gdk_window_get_events(nint window);
    [LibraryImport("libgdk-3.so.0")] internal static partial void gdk_window_set_events(nint window, int events);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void g_signal_stop_emission_by_name(nint instance, string name);
}
