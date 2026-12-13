using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

public sealed partial class LinuxDesktopBackend
{
    private int _releasePending;
    internal WaylandPointerConstraints? PointerConstraints { get; private set; }
    /// <summary>Whether the compositor offers pointer constraints. Check the window capability for a current pointer.</summary>
    public bool SupportsCursorConfinement => PointerConstraints?.Available == true;

    // Cancellation must still reach GTK when the public dispatcher is full or closing.
    internal void ScheduleConfinementRelease()
    {
        Interlocked.Exchange(ref _releasePending, 1);
        Wake();
    }

    internal void ReleaseConfinements()
    {
        foreach (var window in _windows) window.ReleaseConfinement(cancelledOnly: false);
    }
}

internal sealed partial class LinuxWindow : ICursorConfinementHost
{
    private readonly bool _reservePointer;
    private Confinement? _confinement;
    private static nint DefaultSeat => InteractionNative.gdk_display_get_default_seat(FeatureNative.gdk_display_get_default());
    private bool CanConfinePointer => _reservePointer && _parent is null && _owner.SupportsCursorConfinement &&
        WaylandPointerConstraints.CurrentPointer(DefaultSeat) != 0;

    public ICursorConfinement RequestCursorConfinement(CancellationToken lifetime)
    {
        if (!_owner.Dispatcher.CheckAccess()) throw new InvalidOperationException("Cursor confinement requires the GTK thread.");
        EnsureLive();
        lifetime.ThrowIfCancellationRequested();
        if (!_reservePointer || _parent is not null || _owner.PointerConstraints is not { Available: true } manager)
            throw new NotSupportedException("Wayland pointer constraints require an opted-in top-level window.");
        if (_confinement is not null) throw new InvalidOperationException("The window already owns a pointer constraint.");
        if (InteractionNative.gtk_widget_get_mapped(_window) == 0)
            throw new InvalidOperationException("Cursor confinement requires a mapped window.");
        var seat = DefaultSeat;
        var proxy = manager.Confine(RequireGdkWindow(), WaylandPointerConstraints.CurrentPointer(seat), _root);
        var request = _confinement = new Confinement(this, proxy, seat);
        try { request.Register(lifetime); }
        catch { request.Release(); throw; }
        return request;
    }

    internal void ReleaseConfinement(bool cancelledOnly)
    {
        if (_confinement is { } request && (!cancelledOnly || request.ReleaseRequested)) request.Release();
    }

    // The native listener is tied to the window's existing root. Destroying the proxy
    // discards queued events before CloseOnUi releases the root.
    internal static void PointerConstraintChanged(nint data, nint proxy, bool active)
    {
        using var scope = UiExecutionContext.Suppress();
        if (Target(data)._confinement is not { } request || request.Proxy != proxy) return;
        if (active && !request.ReleaseRequested) request.Activate();
        else request.Release();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DenyPointerLock(nint view, nint permission, nint data)
    {
        if (WaylandPointerConstraints.g_type_check_instance_is_a(permission,
            WaylandPointerConstraints.webkit_pointer_lock_permission_request_get_type()) == 0) return 0;
        WaylandPointerConstraints.webkit_permission_request_deny(permission);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void DeviceRemoved(nint seat, nint device, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        if (seat != DefaultSeat || WaylandPointerConstraints.CurrentPointer(seat) == 0)
            host._confinement?.Release();
    }

    private sealed class Confinement(LinuxWindow owner, nint proxy, nint seat) : ICursorConfinement
    {
        private readonly TaskCompletionSource<bool> activation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration registration;
        private int releaseRequested;
        private volatile CursorConfinementState state;
        public CursorConfinementState State => state;
        public Task<bool> Activation => activation.Task;
        public Task Completion => completion.Task;
        internal nint Proxy => proxy;
        internal bool ReleaseRequested => Volatile.Read(ref releaseRequested) != 0;
        private readonly nint retainedSeat = Native.g_object_ref(seat);
        private ulong deviceRemoved;
        internal unsafe void Register(CancellationToken token)
        {
            deviceRemoved = Native.g_signal_connect_data(retainedSeat, "device-removed",
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&DeviceRemoved, owner._root, 0, 0);
            if (deviceRemoved == 0) throw new InvalidOperationException("GTK could not monitor the pointer device.");
            registration = token.UnsafeRegister(static item => ((Confinement)item!).RequestRelease(), this);
        }
        internal void Activate()
        {
            state = CursorConfinementState.Active;
            activation.TrySetResult(true);
        }
        private void RequestRelease()
        {
            if (Interlocked.Exchange(ref releaseRequested, 1) == 0) owner._owner.ScheduleConfinementRelease();
        }
        internal void Release()
        {
            if (!ReferenceEquals(owner._confinement, this)) return;
            owner._confinement = null;
            Interlocked.Exchange(ref releaseRequested, 1);
            registration.Unregister();
            registration = default;
            if (deviceRemoved != 0) Native.g_signal_handler_disconnect(retainedSeat, deviceRemoved);
            Native.g_object_unref(retainedSeat);
            WaylandPointerConstraints.Destroy(proxy);
            state = CursorConfinementState.Released;
            activation.TrySetResult(false);
            completion.TrySetResult();
        }
        public ValueTask DisposeAsync()
        {
            if (owner._owner.Dispatcher.CheckAccess()) Release();
            else RequestRelease();
            return new(Completion);
        }
    }
}
