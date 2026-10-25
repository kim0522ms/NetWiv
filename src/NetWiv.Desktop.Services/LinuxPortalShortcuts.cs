using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    private readonly List<LinuxPortalShortcuts> portalShortcuts = [];
    public async ValueTask<IReadOnlyList<IDesktopShortcutRegistration>> RegisterShortcutsAsync(IReadOnlyList<Shortcut> values,
        INativeWindowHandle? parent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var copy = values.ToArray();
        var operation = await dispatcher.InvokeAsync(() =>
        {
            VerifyAccess();
            if (copy.Length == 0) return Task.FromResult<IReadOnlyList<IDesktopShortcutRegistration>>([]);
            if (DisplayBackend == "GdkX11Display") return Task.FromResult(RegisterShortcuts(copy));
            if (!LinuxPortalShortcuts.Available) throw new NotSupportedException("The session has no GlobalShortcuts portal.");
            var portal = new LinuxPortalShortcuts(dispatcher, () => portalShortcuts.RemoveAll(p => p.Completion.IsCompletedSuccessfully));
            portalShortcuts.Add(portal);
            return portal.RegisterAsync(copy, parent, cancellationToken);
        }, cancellationToken).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }
}

internal sealed class LinuxPortalShortcuts : IDisposable
{
    private const string Service = "org.freedesktop.portal.Desktop", Path = "/org/freedesktop/portal/desktop", Interface = "org.freedesktop.portal.GlobalShortcuts";
    private readonly IUiDispatcher dispatcher;
    private readonly Action removed;
    private readonly LinuxBus bus;
    private readonly CancellationTokenSource lifetime = new();
    private readonly UiExecutionGuard guard;
    internal sealed class PendingRequest
    {
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private nint result;
        private int abandoned;
        internal bool ResponseReceived, CloseRequested, MethodRejected;
        internal void Complete(nint value)
        {
            Volatile.Write(ref result, value);
            if (Volatile.Read(ref abandoned) != 0 || !Completion.TrySetResult()) ReleaseResult();
        }
        internal nint TakeResult() => Interlocked.Exchange(ref result, 0) is var value && value != 0 ? value : throw new InvalidDataException("The portal response has no owned results.");
        internal void ReleaseResult() { var value = Interlocked.Exchange(ref result, 0); if (value != 0) LinuxNative.g_variant_unref(value); }
        internal void AbandonResult() { Interlocked.Exchange(ref abandoned, 1); ReleaseResult(); }
    }
    private readonly Dictionary<string, PendingRequest> requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Registration> registrations = new(StringComparer.Ordinal);
    private readonly string sender;
    private uint responseSubscription, activationSubscription, deactivationSubscription;
    private int subscriptionsRemaining = 3;
    private int closesRemaining;
    private Exception? closeFailure;
    private bool busReleased;
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Completion => completion.Task;
    internal bool NativeOwnersReleased => busReleased && subscriptionsRemaining == 0 && closesRemaining == 0;
    private string? session;
    private bool registering = true, cleaned;
    internal bool IsDisposed { get; private set; }
    internal static bool Available
    {
        get
        {
            try
            {
                using var bus = new LinuxBus(CancellationToken.None);
                var value = bus.Call(Service, Path, "org.freedesktop.DBus.Properties", "Get", "(" + LinuxBus.Quote(Interface) + ", 'version')");
                LinuxNative.g_variant_unref(value); return true;
            }
            catch (InvalidOperationException) { return false; }
        }
    }
    internal unsafe LinuxPortalShortcuts(IUiDispatcher dispatcher, Action removed)
    {
        this.dispatcher = dispatcher; this.removed = removed;
        guard = UiExecutionContext.Capture();
        bus = new LinuxBus(CancellationToken.None);
        sender = LinuxNative.Utf8(LinuxPortalNative.g_dbus_connection_get_unique_name(bus.Connection)).TrimStart(':').Replace('.', '_');
        var responseRoot = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        var activationRoot = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        var deactivationRoot = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        responseSubscription = LinuxPortalNative.g_dbus_connection_signal_subscribe(bus.Connection, Service, "org.freedesktop.portal.Request", "Response", null, null, 0,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)&Signal, responseRoot,
            (nint)(delegate* unmanaged[Cdecl]<nint, void>)&ReleaseSignal);
        deactivationSubscription = LinuxPortalNative.g_dbus_connection_signal_subscribe(bus.Connection, Service, Interface, "Deactivated", Path, null, 0,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)&Signal, deactivationRoot,
            (nint)(delegate* unmanaged[Cdecl]<nint, void>)&ReleaseSignal);
        activationSubscription = LinuxPortalNative.g_dbus_connection_signal_subscribe(bus.Connection, Service, Interface, "Activated", Path, null, 0,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, void>)&Signal, activationRoot,
            (nint)(delegate* unmanaged[Cdecl]<nint, void>)&ReleaseSignal);
    }
    internal async Task<IReadOnlyList<IDesktopShortcutRegistration>> RegisterAsync(Shortcut[] shortcuts, INativeWindowHandle? parent, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        token = linked.Token;
        using var cancellation = token.Register(bus.Cancel);
        try
        {
            if (shortcuts.Distinct().Count() != shortcuts.Length) throw new ArgumentException("A shortcut batch contains duplicates.", nameof(shortcuts));
            if (shortcuts.Select(Trigger).Distinct(StringComparer.Ordinal).Count() != shortcuts.Length) throw new ArgumentException("Shortcut modifiers resolve to the same Linux trigger.", nameof(shortcuts));
            var tokenId = "netwiv" + Guid.NewGuid().ToString("N");
            session = Path + "/session/" + sender + "/" + tokenId;
            var created = await RequestAsync("CreateSession", requestToken => "({'handle_token': <" + LinuxBus.Quote(requestToken) + ">, 'session_handle_token': <" + LinuxBus.Quote(tokenId) + ">},)", token).ConfigureAwait(false);
            try
            {
                var handle = LinuxPortalNative.g_variant_lookup_value(created, "session_handle", 0);
                if (handle == 0) throw new InvalidDataException("The portal did not return a session.");
                try { if (LinuxNative.Utf8(LinuxNative.g_variant_get_string(handle, out _)) != session) throw new InvalidDataException("The portal returned an unexpected session owner."); }
                finally { LinuxNative.g_variant_unref(handle); }
            }
            finally { LinuxNative.g_variant_unref(created); }
            var entries = await dispatcher.InvokeSystemAsync(() => shortcuts.Select((shortcut, index) =>
            {
                guard.Validate();
                var id = "shortcut" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                registrations.Add(id, new Registration(this, shortcut));
                return "(" + LinuxBus.Quote(id) + ", {'description': <" + LinuxBus.Quote(shortcut.ToString()) + ">, 'preferred_trigger': <" + LinuxBus.Quote(Trigger(shortcut)) + ">})";
            }).ToArray()).ConfigureAwait(false);
            await using var exported = await LinuxPortalParent.ExportAsync(dispatcher, parent, token).ConfigureAwait(false);
            var bound = await RequestAsync("BindShortcuts", requestToken => "(objectpath " + LinuxBus.Quote(session) + ", @a(sa{sv}) [" + string.Join(",", entries) + "], " + LinuxBus.Quote(exported.Value) + ", {'handle_token': <" + LinuxBus.Quote(requestToken) + ">})", token).ConfigureAwait(false);
            try
            {
                var accepted = LinuxPortalNative.g_variant_lookup_value(bound, "shortcuts", 0);
                if (accepted == 0) throw new InvalidDataException("The portal did not return shortcut bindings.");
                try
                {
                    HashSet<string> ids = [];
                    for (nuint index = 0; index < LinuxPortalNative.g_variant_n_children(accepted); index++)
                    {
                        var entry = LinuxNative.g_variant_get_child_value(accepted, index);
                        var id = LinuxNative.g_variant_get_child_value(entry, 0);
                        try { ids.Add(LinuxNative.Utf8(LinuxNative.g_variant_get_string(id, out _))); }
                        finally { LinuxNative.g_variant_unref(id); LinuxNative.g_variant_unref(entry); }
                    }
                    if (!ids.SetEquals(registrations.Keys)) throw new InvalidOperationException("The portal accepted only part of the shortcut batch; the session was rolled back.");
                }
                finally { LinuxNative.g_variant_unref(accepted); }
            }
            finally { LinuxNative.g_variant_unref(bound); }
            guard.Validate(); token.ThrowIfCancellationRequested();
            return registrations.Values.Cast<IDesktopShortcutRegistration>().ToArray();
        }
        catch
        {
            var cancelled = token.IsCancellationRequested;
            await dispatcher.InvokeSystemAsync(() => { Dispose(); return true; }).ConfigureAwait(false);
            if (cancelled) throw new OperationCanceledException(token);
            throw;
        }
        finally
        {
            await dispatcher.InvokeSystemAsync(() => { registering = false; if (IsDisposed) Cleanup(); return true; }).ConfigureAwait(false);
        }
    }
    private async Task<nint> RequestAsync(string method, Func<string, string> parameters, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var id = "netwiv" + Guid.NewGuid().ToString("N");
        var path = Path + "/request/" + sender + "/" + id;
        var pending = new PendingRequest();
        await dispatcher.InvokeSystemAsync(() => { guard.Validate(); ObjectDisposedException.ThrowIf(IsDisposed, this); requests.Add(path, pending); return true; }).ConfigureAwait(false);
        try
        {
            nint returned;
            try { returned = await Task.Run(() => { guard.Validate(); token.ThrowIfCancellationRequested(); return bus.Call(Service, Path, Interface, method, parameters(id)); }).ConfigureAwait(false); }
            catch (LinuxBus.RemoteFailure failure) when (failure.Name is "org.freedesktop.DBus.Error.AccessDenied" or "org.freedesktop.DBus.Error.InvalidArgs"
                or "org.freedesktop.DBus.Error.UnknownMethod" or "org.freedesktop.portal.Error.NotAllowed" or "org.freedesktop.portal.Error.InvalidArgument")
            {
                // An explicit method rejection created no request/session to close; transport uncertainty still closes the predicted owner.
                pending.MethodRejected = true;
                if (method == "CreateSession") session = null;
                throw;
            }
            try
            {
                var handle = LinuxNative.g_variant_get_child_value(returned, 0);
                try { if (LinuxNative.Utf8(LinuxNative.g_variant_get_string(handle, out _)) != path) throw new InvalidDataException("The portal returned an unexpected request owner."); }
                finally { LinuxNative.g_variant_unref(handle); }
            }
            finally { LinuxNative.g_variant_unref(returned); }
            using var cancellation = token.Register(() =>
            {
                try { dispatcher.PostSystem(() => { CloseRequest(path, pending); pending.Completion.TrySetCanceled(token); }); }
                catch (InvalidOperationException error) { pending.Completion.TrySetException(error); }
            });
            await pending.Completion.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return pending.TakeResult();
        }
        finally
        {
            pending.AbandonResult();
            await dispatcher.InvokeSystemAsync(() => { if (!pending.ResponseReceived) CloseRequest(path, pending); requests.Remove(path); return true; }).ConfigureAwait(false);
        }
    }
    private static string Trigger(Shortcut shortcut)
    {
        var (key, _) = LinuxMenuDriver.Resolve(shortcut);
        var name = LinuxNative.Utf8(LinuxPortalNative.gdk_keyval_name(key));
        var modifiers = shortcut.Modifiers;
        return ((modifiers & (ShortcutModifiers.Control | ShortcutModifiers.Primary)) != 0 ? "CTRL+" : "")
            + (modifiers.HasFlag(ShortcutModifiers.Alt) ? "ALT+" : "") + (modifiers.HasFlag(ShortcutModifiers.Shift) ? "SHIFT+" : "")
            + (modifiers.HasFlag(ShortcutModifiers.Super) ? "LOGO+" : "") + name;
    }
    private sealed record PendingClose(LinuxPortalShortcuts Owner, nint Connection);
    private unsafe void Close(string path, string iface)
    {
        // A queued async call alone does not keep the last external connection reference alive until delivery.
        var connection = LinuxNative.g_object_ref(bus.Connection);
        var root = GCHandle.ToIntPtr(GCHandle.Alloc(new PendingClose(this, connection)));
        closesRemaining++;
        LinuxPortalNative.g_dbus_connection_call(connection, Service, path, iface, "Close", 0, 0, 0, 15000, 0,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&CloseFinished, root);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CloseFinished(nint connection, nint result, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var root = GCHandle.FromIntPtr(data);
        var pending = (PendingClose)root.Target!;
        nint response = 0, error = 0;
        try
        {
            response = LinuxPortalNative.g_dbus_connection_call_finish(connection, result, out error);
            if (error != 0)
            {
                var remote = LinuxNative.g_dbus_error_get_remote_error(error);
                try
                {
                    // An absent object has already retired its lease. Other failures cannot prove unregister.
                    if (LinuxNative.Utf8(remote) != "org.freedesktop.DBus.Error.UnknownObject")
                    {
                        var owned = error; error = 0;
                        var failure = LinuxNative.Error(owned, "Portal close failed");
                        pending.Owner.closeFailure ??= failure;
                    }
                }
                finally { if (remote != 0) LinuxNative.g_free(remote); }
            }
            else if (response == 0) pending.Owner.closeFailure ??= new InvalidDataException("Portal close returned no acknowledgement.");
        }
        catch (Exception failure) { pending.Owner.closeFailure ??= failure; }
        finally
        {
            if (response != 0) LinuxNative.g_variant_unref(response);
            if (error != 0) LinuxNative.g_error_free(error);
            LinuxNative.g_object_unref(pending.Connection);
            root.Free();
            pending.Owner.closesRemaining--;
            pending.Owner.TryCompleteCleanup();
        }
    }
    private void CloseRequest(string path, PendingRequest pending)
    {
        if (pending.ResponseReceived || pending.CloseRequested || pending.MethodRejected) return;
        pending.CloseRequested = true;
        Close(path, "org.freedesktop.portal.Request");
    }
    public void Dispose()
    {
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("Portal sessions must close on the GTK owner thread.");
        if (IsDisposed) return;
        IsDisposed = true;
        lifetime.Cancel();
        bus.Cancel();
        foreach (var pair in requests) { CloseRequest(pair.Key, pair.Value); pair.Value.Completion.TrySetCanceled(); }
        foreach (var lease in registrations.Values) lease.Disposed = true;
        if (session is not null) Close(session, "org.freedesktop.portal.Session");
        if (!registering) Cleanup();
    }
    private void Cleanup()
    {
        if (cleaned) return; cleaned = true;
        LinuxPortalNative.g_dbus_connection_signal_unsubscribe(bus.Connection, responseSubscription);
        LinuxPortalNative.g_dbus_connection_signal_unsubscribe(bus.Connection, activationSubscription);
        LinuxPortalNative.g_dbus_connection_signal_unsubscribe(bus.Connection, deactivationSubscription);
        bus.Dispose();
        lifetime.Dispose();
        busReleased = true;
        TryCompleteCleanup();
    }
    private sealed class Registration(LinuxPortalShortcuts owner, Shortcut shortcut) : IDesktopShortcutRegistration
    {
        public Shortcut Shortcut { get; } = shortcut;
        internal bool Disposed;
        public event Action? Activated;
        public event Action? Released;
        internal void Notify() { using var scope = UiExecutionContext.Suppress(); if (!Disposed && (owner.dispatcher is not QueuedUiDispatcher queue || queue.IsAdmissionOpen)) Activated?.Invoke(); }
        internal void NotifyReleased() { using var scope = UiExecutionContext.Suppress(); if (!Disposed && (owner.dispatcher is not QueuedUiDispatcher queue || queue.IsAdmissionOpen)) Released?.Invoke(); }
        public void Dispose() { if (!Disposed) owner.Dispose(); } // Portal sessions bind/unbind as one atomic batch.
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Signal(nint connection, nint sender, nint path, nint iface, nint member, nint parameters, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var owner = (LinuxPortalShortcuts)GCHandle.FromIntPtr(data).Target!;
        if (owner.IsDisposed) return;
        try
        {
            if (LinuxNative.Utf8(member) == "Response")
            {
                if (!owner.requests.TryGetValue(LinuxNative.Utf8(path), out var pending)) return;
                if (pending.ResponseReceived) return;
                pending.ResponseReceived = true;
                var code = LinuxNative.g_variant_get_child_value(parameters, 0);
                var results = LinuxNative.g_variant_get_child_value(parameters, 1);
                try
                {
                    if (LinuxNative.g_variant_get_uint32(code) != 0) pending.Completion.TrySetException(new OperationCanceledException("The portal rejected shortcut registration."));
                    else { pending.Complete(results); results = 0; }
                }
                finally { LinuxNative.g_variant_unref(code); if (results != 0) LinuxNative.g_variant_unref(results); }
            }
            else
            {
                var session = LinuxNative.g_variant_get_child_value(parameters, 0);
                var id = LinuxNative.g_variant_get_child_value(parameters, 1);
                try
                {
                    if (LinuxNative.Utf8(LinuxNative.g_variant_get_string(session, out _)) == owner.session
                        && owner.registrations.TryGetValue(LinuxNative.Utf8(LinuxNative.g_variant_get_string(id, out _)), out var registration))
                        owner.dispatcher.PostSystem(LinuxNative.Utf8(member) == "Deactivated" ? registration.NotifyReleased : registration.Notify);
                }
                finally { LinuxNative.g_variant_unref(session); LinuxNative.g_variant_unref(id); }
            }
        }
        catch (Exception error) { foreach (var request in owner.requests.Values) request.Completion.TrySetException(error); }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ReleaseSignal(nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var root = GCHandle.FromIntPtr(data);
        var owner = (LinuxPortalShortcuts)root.Target!;
        root.Free();
        owner.subscriptionsRemaining--;
        owner.TryCompleteCleanup();
    }
    private void TryCompleteCleanup()
    {
        if (!busReleased || subscriptionsRemaining != 0 || closesRemaining != 0) return;
        if (closeFailure is { } failure ? completion.TrySetException(failure) : completion.TrySetResult()) removed();
    }
}
internal static partial class LinuxPortalNative
{
    [LibraryImport(LinuxNative.Gio)] internal static partial nint g_dbus_connection_get_unique_name(nint connection);
    [LibraryImport(LinuxNative.Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial uint g_dbus_connection_signal_subscribe(nint connection, string sender, string iface, string member, string? path, string? arg0, int flags, nint callback, nint data, nint destroy);
    [LibraryImport(LinuxNative.Gio)] internal static partial void g_dbus_connection_signal_unsubscribe(nint connection, uint id);
    [LibraryImport(LinuxNative.Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial void g_dbus_connection_call(nint connection, string bus, string path, string iface, string method, nint parameters, nint replyType, int flags, int timeout, nint cancellable, nint callback, nint data);
    [LibraryImport(LinuxNative.Gio)] internal static partial nint g_dbus_connection_call_finish(nint connection, nint result, out nint error);
    [LibraryImport(LinuxNative.Glib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_variant_lookup_value(nint dictionary, string key, nint type);
    [LibraryImport(LinuxNative.Glib)] internal static partial nuint g_variant_n_children(nint value);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_keyval_name(uint key);
}
