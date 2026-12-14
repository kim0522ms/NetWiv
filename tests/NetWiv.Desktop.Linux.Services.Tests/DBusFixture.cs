using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

// Synthetic protocol peer, not a notification presenter or compositor hotkey implementation.
// Protocols: specifications.freedesktop.org/notification/latest/protocol.html;
// flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.GlobalShortcuts.html.
internal sealed partial class DBusFixture : IAsyncDisposable
{
    private const string PortalPath = "/org/freedesktop/portal/desktop";
    private const string PortalInterface = "org.freedesktop.portal.GlobalShortcuts";
    private const string PortalName = "org.freedesktop.portal.Desktop";
    private readonly Process daemon;
    private readonly string? previousAddress;
    private readonly string? previousNativeAddress;
    private readonly string address;
    private readonly Thread server;
    private readonly ManualResetEventSlim stopped = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> requests = new(StringComparer.Ordinal);
    private readonly List<uint> objects = [];
    private nint connection, stranger, context;
    private Exception? failure;
    private int notificationFailure, behavior, closedSessions, closedRequests, denySessionClose;
    private int soundCapability = 1, imageCapability = 1;
    private Notification? notification;
    private Session? latest;
    private bool disposed;
    internal enum Response { Approve, Deny, Error, Hold, Partial }
    internal sealed record Notification(string Application, uint ReplacesId, string Icon, string Title, string Body, nuint Actions, nuint Hints, int Expiry,
        string? SoundName = null, bool? SuppressSound = null, NotificationImage? Image = null);
    internal sealed record NotificationImage(int Width, int Height, int Stride, bool Alpha, int Bits, int Channels, byte[] Pixels);
    private sealed record Session(string Path, string Sender) { internal string[] Ids = []; internal string[] Triggers = []; }
    internal Notification? LastNotification => Volatile.Read(ref notification);
    internal bool NotificationFailure { set => Volatile.Write(ref notificationFailure, value ? 1 : 0); }
    internal Response PortalResponse { set => Volatile.Write(ref behavior, (int)value); }
    internal int ClosedSessions => Volatile.Read(ref closedSessions);
    internal int ClosedRequests => Volatile.Read(ref closedRequests);

    private DBusFixture(Process daemon, string address)
    {
        this.daemon = daemon; this.address = address;
        previousAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        var previousNative = Native.g_getenv("DBUS_SESSION_BUS_ADDRESS");
        previousNativeAddress = previousNative == 0 ? null : Text(previousNative);
        // .NET's Unix environment cache does not update libc/GIO. This fresh child
        // has not created GTK/GDBus clients; set the native value before starting them.
        if (Native.g_setenv("DBUS_SESSION_BUS_ADDRESS", address, 1) == 0)
            throw new InvalidOperationException("Could not select the private native test bus.");
        Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", address);
        server = new Thread(Serve) { IsBackground = true, Name = "Synthetic D-Bus protocol peer" };
        server.Start();
    }

    internal static async Task<DBusFixture> StartAsync()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (Environment.GetEnvironmentVariable("NETWIV_TEST_PRIVATE_DBUS_CHILD") != "1")
            throw new InvalidOperationException("The private D-Bus fixture requires a fresh dedicated test child before any shared GDBus client is created.");
        var start = new ProcessStartInfo("dbus-daemon") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--session"); start.ArgumentList.Add("--nofork"); start.ArgumentList.Add("--print-address=1");
        start.ArgumentList.Add("--address=unix:tmpdir=/var/tmp");
        var daemon = Process.Start(start) ?? throw new InvalidOperationException("Could not start the private test bus.");
        DBusFixture? fixture = null;
        try
        {
            var address = await daemon.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (string.IsNullOrEmpty(address) || !address.StartsWith("unix:", StringComparison.Ordinal))
                throw new InvalidOperationException("The private test bus returned no Unix address.");
            fixture = new(daemon, address);
            await fixture.ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return fixture;
        }
        catch
        {
            if (fixture is not null) await fixture.DisposeAsync();
            else
            {
                if (!daemon.HasExited) daemon.Kill();
                await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                daemon.Dispose();
            }
            throw;
        }
    }

    internal async Task VerifyAsync(DesktopSession desktop, LinuxDesktopServices services, Action? callbackProbe = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using (var productionBus = new LinuxBus(token))
        {
            var identity = productionBus.Call("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId", "()");
            try { Check(String(identity, 0) == ReadPrivateBusId(connection), "Production GDBus client is on the owned private bus before any notification is sent"); }
            finally { Native.g_variant_unref(identity); }
        }
        var receipt = await services.SendNotificationAsync(new NotificationOptions
        { ApplicationId = "org.netwiv.synthetic", Title = "Synthetic 'title' 한국어", Body = "Synthetic \\ body" }, token);
        Check(receipt.Id == "41" && LastNotification == new Notification("org.netwiv.synthetic", 0, "", "Synthetic 'title' 한국어", "Synthetic \\ body", 0, 0, -1),
            "Notify arguments, UTF-8 and receipt through production GDBus");
        NotificationFailure = true;
        await ExpectAsync<InvalidOperationException>(() => services.SendNotificationAsync(new NotificationOptions { ApplicationId = "org.netwiv.synthetic", Title = "Error", Body = "Synthetic denial" }, token).AsTask());
        NotificationFailure = false;

        var soundRequest = new NotificationOptions { ApplicationId = "org.netwiv.synthetic", Title = "Synthetic options", Body = "Private protocol fixture only." };
        await services.SendNotificationAsync(soundRequest with { Sound = NotificationSound.Named, SoundName = "message-new-instant", IconName = "dialog-information" }, token);
        Check(LastNotification is { Icon: "dialog-information", SoundName: "message-new-instant", SuppressSound: null, Hints: 1 },
            "Named sound and theme icon arrive through production GVariant/D-Bus with exact hint types");
        Volatile.Write(ref soundCapability, 0);
        await services.SendNotificationAsync(soundRequest with { Sound = NotificationSound.Silent }, token);
        Check(LastNotification is { SuppressSound: true, SoundName: null, Hints: 1 }, "Silent sound uses suppress-sound even when sound capability is absent");
        var previous = LastNotification;
        await ExpectAsync<NotSupportedException>(() => services.SendNotificationAsync(soundRequest with { Sound = NotificationSound.Named, SoundName = "message-new-instant" }, token).AsTask());
        Check(ReferenceEquals(previous, LastNotification), "Missing named-sound capability rejects before Notify mutation");
        Volatile.Write(ref soundCapability, 1);
        byte[] pixels = [1, 2, 3, 4, 5, 6, 7, 8];
        await services.SendNotificationAsync(soundRequest with { Icon = new PixelBuffer(2, 1, pixels) }, token);
        var imageNotification = LastNotification;
        Check(imageNotification is { Icon: "", Image: { Width: 2, Height: 1, Stride: 8, Alpha: true, Bits: 8, Channels: 4 } transferred } &&
            transferred.Pixels.SequenceEqual(pixels), "Owned RGBA image arrives as standard iiibiiay image-data with exact bytes");
        Volatile.Write(ref imageCapability, 0);
        previous = LastNotification;
        await ExpectAsync<NotSupportedException>(() => services.SendNotificationAsync(soundRequest with { Icon = new PixelBuffer(2, 1, pixels) }, token).AsTask());
        Check(ReferenceEquals(previous, LastNotification), "Missing image capability rejects before Notify mutation");
        Volatile.Write(ref imageCapability, 1);

        var shortcuts = new[] { new Shortcut(ShortcutKey.K, ShortcutModifiers.Control), new Shortcut(ShortcutKey.F12, ShortcutModifiers.Alt) };
        LinuxPortalShortcuts? portal = null;
        async Task<IReadOnlyList<IDesktopShortcutRegistration>> Register()
        {
            portal = await desktop.Dispatcher.InvokeAsync(() => new LinuxPortalShortcuts(desktop.Dispatcher, () => { }), token);
            return await portal.RegisterAsync(shortcuts, null, token).WaitAsync(token);
        }
        try
        {
            var leases = await Register();
            var session = latest ?? throw new InvalidOperationException("No actual portal session was created.");
            Check(session.Ids.SequenceEqual(["shortcut0", "shortcut1"]) && session.Triggers.SequenceEqual(["CTRL+k", "ALT+F12"]),
                "CreateSession and BindShortcuts sender tokens and trigger arguments");
            await Task.Run(() => RejectForeignClose(session.Path), token);
            var activation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var activations = 0; var releases = 0;
            leases[0].Activated += () => { callbackProbe?.Invoke(); Interlocked.Increment(ref activations); activation.TrySetResult(); };
            leases[0].Released += () => { callbackProbe?.Invoke(); Interlocked.Increment(ref releases); release.TrySetResult(); };
            EmitShortcut(true, session.Path + "_foreign");
            EmitShortcut(true, session.Path, untrusted: true);
            // Order the foreign sender before the trusted release on the same bus.
            _ = ReadPrivateBusId(stranger);
            EmitShortcut(true, session.Path); EmitShortcut(false, session.Path);
            await activation.Task.WaitAsync(token); await release.Task.WaitAsync(token);
            Check(activations == 1 && releases == 1, "Actual GDBus activation/release delivery rejects foreign session and unauthenticated signal sender");
            var closed = ClosedSessions;
            await desktop.Dispatcher.InvokeAsync(() => { foreach (var lease in leases) lease.Dispose(); return true; }, token);
            await portal!.Completion.WaitAsync(token);
            await WaitAsync(() => ClosedSessions == closed + 1, token);
            await ExpectAsync<InvalidOperationException>(() => Task.Run(() =>
            {
                using var client = new LinuxBus(token);
                var result = client.Call(PortalName, session.Path, "org.freedesktop.portal.Session", "Close", "()");
                Native.g_variant_unref(result);
            }, token));
            EmitShortcut(true, session.Path); EmitShortcut(false, session.Path);
            _ = ReadPrivateBusId(connection);
            Check(portal.NativeOwnersReleased && activations == 1 && releases == 1 && ClosedSessions == closed + 1, "Session Close is sent once and disposed registrations reject late events");

            foreach (var response in new[] { Response.Deny, Response.Error, Response.Partial })
            {
                PortalResponse = response;
                closed = ClosedSessions;
                if (response == Response.Deny) await ExpectAsync<OperationCanceledException>(async () => { await Register(); });
                else await ExpectAsync<InvalidOperationException>(async () => { await Register(); });
                await portal!.Completion.WaitAsync(token);
                if (response != Response.Error) await WaitAsync(() => ClosedSessions == closed + 1, token);
                Check(true, "Portal " + response + " rejects registration and releases native subscription roots");
            }
            PortalResponse = Response.Hold;
            var priorRequests = ClosedRequests;
            closed = ClosedSessions;
            using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                portal = await desktop.Dispatcher.InvokeAsync(() => new LinuxPortalShortcuts(desktop.Dispatcher, () => { }), token);
                var pending = portal.RegisterAsync(shortcuts, null, cancellation.Token);
                await WaitAsync(() => requests.Count != 0, token);
                cancellation.Cancel();
                await ExpectAsync<OperationCanceledException>(async () => { await pending.WaitAsync(token); });
                await portal.Completion.WaitAsync(token);
                await WaitAsync(() => ClosedRequests == priorRequests + 1 && ClosedSessions == closed + 1, token);
                Check(true, "Pending portal cancellation closes actual Request and Session objects");
            }
            PortalResponse = Response.Approve;
            var deniedLeases = await Register();
            var deniedPortal = portal!;
            var deniedSession = latest!;
            closed = ClosedSessions;
            Volatile.Write(ref denySessionClose, 1);
            try
            {
                await desktop.Dispatcher.InvokeAsync(() => { foreach (var lease in deniedLeases) lease.Dispose(); return true; }, token);
                await ExpectAsync<InvalidOperationException>(() => deniedPortal.Completion.WaitAsync(TimeSpan.FromSeconds(5), token));
                Check(deniedPortal.NativeOwnersReleased && deniedPortal.Completion.IsFaulted && ClosedSessions == closed && sessions.ContainsKey(deniedSession.Path),
                    "Session.Close denial releases native owners and faults cleanup instead of claiming unregister");
            }
            finally
            {
                Volatile.Write(ref denySessionClose, 0);
                if (deniedPortal.Completion.IsCompleted) portal = null;
            }
            ThrowIfFailed();
            Console.WriteLine("PASS: synthetic private-bus Notifications and GlobalShortcuts production GDBus protocol (desktop host presentation and real global key routing unverified)");
        }
        finally
        {
            if (portal is not null)
            {
                await desktop.Dispatcher.InvokeAsync(() => { portal.Dispose(); return true; });
                await portal.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private void EmitShortcut(bool pressed, string session, bool untrusted = false)
    {
        Emit(untrusted ? stranger : connection, PortalPath, PortalInterface, pressed ? "Activated" : "Deactivated",
            "(objectpath " + Quote(session) + ", 'shortcut0', uint64 123, @a{sv} {})");
    }

    private void RejectForeignClose(string session)
    {
        var parameters = Parse("()");
        try
        {
            var result = Native.g_dbus_connection_call_sync(stranger, PortalName, session, "org.freedesktop.portal.Session", "Close", parameters, 0, 0, 5000, 0, out var error);
            if (result != 0) { Native.g_variant_unref(result); throw new InvalidOperationException("A foreign sender closed another client's synthetic session."); }
            var denied = Error(error);
            if (!denied.Message.Contains("AccessDenied", StringComparison.Ordinal)) throw new InvalidOperationException("Wrong-owner close did not return an authorization denial.", denied);
        }
        finally { Native.g_variant_unref(parameters); }
    }

    private string ReadPrivateBusId(nint sender)
    {
        var parameters = Parse("()");
        try
        {
            var result = Native.g_dbus_connection_call_sync(sender, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId", parameters, 0, 0, 5000, 0, out var error);
            if (result == 0) throw Error(error);
            try { return String(result, 0); }
            finally { Native.g_variant_unref(result); }
        }
        finally { Native.g_variant_unref(parameters); }
    }

    private unsafe void Serve()
    {
        var root = GCHandle.Alloc(this);
        context = Native.g_main_context_new();
        Native.g_main_context_push_thread_default(context);
        try
        {
            connection = Connect(); stranger = Connect();
            Own("org.freedesktop.Notifications"); Own(PortalName);
            Register("/org/freedesktop/Notifications", "org.freedesktop.Notifications", NotificationXml, GCHandle.ToIntPtr(root));
            Register(PortalPath, PortalInterface, PortalXml, GCHandle.ToIntPtr(root));
            ready.TrySetResult();
            while (!stopped.IsSet) { while (Native.g_main_context_iteration(context, 0) != 0) { } stopped.Wait(2); }
        }
        catch (Exception error) { failure = error; ready.TrySetException(error); }
        finally
        {
            foreach (var id in objects) Native.g_dbus_connection_unregister_object(connection, id);
            if (stranger != 0) { Native.g_dbus_connection_close_sync(stranger, 0, out var error); if (error != 0) Native.g_error_free(error); Native.g_object_unref(stranger); }
            if (connection != 0) { Native.g_dbus_connection_close_sync(connection, 0, out var error); if (error != 0) Native.g_error_free(error); Native.g_object_unref(connection); }
            while (Native.g_main_context_iteration(context, 0) != 0) { }
            Native.g_main_context_pop_thread_default(context); Native.g_main_context_unref(context); root.Free();
        }
    }

    private nint Connect()
    {
        var value = Native.g_dbus_connection_new_for_address_sync(address, 9, 0, 0, out var error);
        if (value == 0) throw Error(error);
        Native.g_dbus_connection_set_exit_on_close(value, 0);
        return value;
    }
    private void Own(string name)
    {
        var parameters = Parse("(" + Quote(name) + ", uint32 4)"); // DO_NOT_QUEUE; never replace another owner.
        try
        {
            var result = Native.g_dbus_connection_call_sync(connection, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", parameters, 0, 0, 5000, 0, out var error);
            if (result == 0) throw Error(error);
            try { if (UInt(result, 0) != 1) throw new InvalidOperationException("Synthetic service name was not acquired exclusively."); }
            finally { Native.g_variant_unref(result); }
        }
        finally { Native.g_variant_unref(parameters); }
    }
    private unsafe void Register(string path, string iface, string xml, nint data)
    {
        var node = Native.g_dbus_node_info_new_for_xml(xml, out var error);
        if (node == 0) throw Error(error);
        var table = stackalloc nint[11];
        for (var index = 0; index < 11; index++) table[index] = 0;
        table[0] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint, void>)&Method;
        table[1] = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, nint, nint, nint>)&Property;
        try
        {
            var id = Native.g_dbus_connection_register_object(connection, path, Native.g_dbus_node_info_lookup_interface(node, iface), (nint)table, data, 0, out error);
            if (id == 0) throw Error(error);
            objects.Add(id);
        }
        finally { Native.g_dbus_node_info_unref(node); }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Method(nint connection, nint sender, nint path, nint iface, nint method, nint parameters, nint invocation, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var owner = (DBusFixture)GCHandle.FromIntPtr(data).Target!;
        try { owner.Handle(Text(sender), Text(path), Text(method), parameters, invocation, data); }
        catch (Exception error)
        {
            owner.failure = error;
            Native.g_dbus_method_invocation_return_dbus_error(invocation, "org.freedesktop.DBus.Error.InvalidArgs", "Synthetic protocol assertion failed.");
        }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint Property(nint connection, nint sender, nint path, nint iface, nint property, nint error, nint data)
    { using var scope = UiExecutionContext.Suppress(); return Parse("uint32 1"); }

    private void Handle(string sender, string path, string method, nint parameters, nint invocation, nint data)
    {
        if (method == "GetCapabilities")
        {
            var capabilities = new List<string>();
            if (Volatile.Read(ref soundCapability) != 0) capabilities.Add("'sound'");
            if (Volatile.Read(ref imageCapability) != 0) capabilities.Add("'icon-static'");
            Return(invocation, "(@as [" + string.Join(',', capabilities) + "],)");
            return;
        }
        if (method == "Notify")
        {
            var hints = Native.g_variant_get_child_value(parameters, 6);
            try
            {
                notification = new(String(parameters, 0), UInt(parameters, 1), String(parameters, 2), String(parameters, 3), String(parameters, 4),
                    Children(parameters, 5), Children(parameters, 6), Int(parameters, 7), OptionalString(hints, "sound-name"), OptionalBoolean(hints, "suppress-sound"), ReadImage(hints));
            }
            finally { Native.g_variant_unref(hints); }
            if (Volatile.Read(ref notificationFailure) != 0) Native.g_dbus_method_invocation_return_dbus_error(invocation, "org.freedesktop.DBus.Error.AccessDenied", "Synthetic notification denial.");
            else Return(invocation, "(uint32 41,)");
            return;
        }
        if (method == "Close")
        {
            if (requests.TryGetValue(path, out var requestOwner) && requestOwner == sender) { requests.TryRemove(path, out _); Interlocked.Increment(ref closedRequests); }
            else if (sessions.TryGetValue(path, out var owned) && owned.Sender == sender)
            {
                if (Volatile.Read(ref denySessionClose) != 0)
                { Native.g_dbus_method_invocation_return_dbus_error(invocation, "org.freedesktop.DBus.Error.AccessDenied", "Synthetic close denial."); return; }
                sessions.TryRemove(path, out _); Interlocked.Increment(ref closedSessions);
            }
            else { Native.g_dbus_method_invocation_return_dbus_error(invocation, "org.freedesktop.DBus.Error.AccessDenied", "Session or request owner mismatch."); return; }
            Return(invocation, "()"); return;
        }
        var mode = (Response)Volatile.Read(ref behavior);
        if (mode == Response.Error) { Native.g_dbus_method_invocation_return_dbus_error(invocation, "org.freedesktop.DBus.Error.AccessDenied", "Synthetic portal denial."); return; }
        var options = Native.g_variant_get_child_value(parameters, method == "CreateSession" ? 0u : 3u);
        string requestPath;
        Session session;
        try
        {
            requestPath = PortalPath + "/request/" + Sender(sender) + "/" + Lookup(options, "handle_token");
            if (method == "CreateSession")
            {
                session = new(PortalPath + "/session/" + Sender(sender) + "/" + Lookup(options, "session_handle_token"), sender);
                if (!sessions.TryAdd(session.Path, session)) throw new InvalidOperationException("Duplicate synthetic session.");
                latest = session;
                Register(session.Path, "org.freedesktop.portal.Session", SessionXml, data);
            }
            else
            {
                if (method != "BindShortcuts" || !sessions.TryGetValue(String(parameters, 0), out session!) || session.Sender != sender)
                    throw new InvalidOperationException("BindShortcuts did not refer to the actual caller's session.");
                if (String(parameters, 2) != "") throw new InvalidOperationException("Synthetic test must not export a real parent window.");
                var entries = Native.g_variant_get_child_value(parameters, 1);
                try
                {
                    var ids = new List<string>(); var triggers = new List<string>();
                    for (nuint index = 0; index < Native.g_variant_n_children(entries); index++)
                    {
                        var entry = Native.g_variant_get_child_value(entries, index);
                        var fields = Native.g_variant_get_child_value(entry, 1);
                        try { ids.Add(String(entry, 0)); triggers.Add(Lookup(fields, "preferred_trigger")); if (Lookup(fields, "description").Length == 0) throw new InvalidOperationException("Missing shortcut description."); }
                        finally { Native.g_variant_unref(fields); Native.g_variant_unref(entry); }
                    }
                    session.Ids = ids.ToArray(); session.Triggers = triggers.ToArray();
                }
                finally { Native.g_variant_unref(entries); }
            }
        }
        finally { Native.g_variant_unref(options); }
        if (!requests.TryAdd(requestPath, sender)) throw new InvalidOperationException("Duplicate synthetic request.");
        Register(requestPath, "org.freedesktop.portal.Request", RequestXml, data);
        Return(invocation, "(objectpath " + Quote(requestPath) + ",)");
        if (mode == Response.Hold) return;
        var result = method == "CreateSession" ? "{'session_handle': <" + Quote(session.Path) + ">}"
            : "{'shortcuts': <@a(sa{sv}) [" + string.Join(",", session.Ids.Take(mode == Response.Partial ? 1 : session.Ids.Length).Select(id => "(" + Quote(id) + ", {'description': <'Synthetic'>, 'trigger_description': <'Synthetic trigger'>})")) + "]>}";
        Emit(connection, requestPath, "org.freedesktop.portal.Request", "Response", "(uint32 " + (mode == Response.Deny && method == "BindShortcuts" ? "1" : "0") + ", " + result + ")");
        requests.TryRemove(requestPath, out _);
    }

    private void ThrowIfFailed() { if (failure is { } error) throw new InvalidOperationException("Synthetic D-Bus peer failed.", error); }
    private static async Task WaitAsync(Func<bool> condition, CancellationToken token)
    { while (!condition()) await Task.Delay(5, token); }
    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static void Check(bool condition, string description)
    { if (!condition) throw new InvalidOperationException(description); Console.WriteLine("PASS: synthetic D-Bus " + description); }
    private static string Sender(string sender) => sender.TrimStart(':').Replace('.', '_');
    private static string Quote(string value) => "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";
    private static string Text(nint value) => Marshal.PtrToStringUTF8(value) ?? "";
    private static nint Parse(string value)
    { var result = Native.g_variant_parse(0, value, 0, 0, out var error); if (result == 0) throw Error(error); return Native.g_variant_ref_sink(result); }
    private static Exception Error(nint error)
    { try { return new InvalidOperationException(error == 0 ? "Synthetic GDBus operation failed." : Text(Marshal.ReadIntPtr(error, 8))); } finally { if (error != 0) Native.g_error_free(error); } }
    private static string String(nint tuple, nuint index)
    { var child = Native.g_variant_get_child_value(tuple, index); try { return Text(Native.g_variant_get_string(child, out _)); } finally { Native.g_variant_unref(child); } }
    private static uint UInt(nint tuple, nuint index)
    { var child = Native.g_variant_get_child_value(tuple, index); try { return Native.g_variant_get_uint32(child); } finally { Native.g_variant_unref(child); } }
    private static int Int(nint tuple, nuint index)
    { var child = Native.g_variant_get_child_value(tuple, index); try { return Native.g_variant_get_int32(child); } finally { Native.g_variant_unref(child); } }
    private static nuint Children(nint tuple, nuint index)
    { var child = Native.g_variant_get_child_value(tuple, index); try { return Native.g_variant_n_children(child); } finally { Native.g_variant_unref(child); } }
    private static string Lookup(nint dictionary, string key)
    { var value = Native.g_variant_lookup_value(dictionary, key, 0); if (value == 0) throw new InvalidOperationException("Missing synthetic protocol option."); try { return Text(Native.g_variant_get_string(value, out _)); } finally { Native.g_variant_unref(value); } }
    private static string? OptionalString(nint dictionary, string key)
    { var value = Native.g_variant_lookup_value(dictionary, key, 0); if (value == 0) return null; try { return Text(Native.g_variant_get_string(value, out _)); } finally { Native.g_variant_unref(value); } }
    private static bool? OptionalBoolean(nint dictionary, string key)
    { var value = Native.g_variant_lookup_value(dictionary, key, 0); if (value == 0) return null; try { return Native.g_variant_get_boolean(value) != 0; } finally { Native.g_variant_unref(value); } }
    private static NotificationImage? ReadImage(nint dictionary)
    {
        var value = Native.g_variant_lookup_value(dictionary, "image-data", 0);
        if (value == 0) return null;
        try
        {
            var alpha = Native.g_variant_get_child_value(value, 3);
            var array = Native.g_variant_get_child_value(value, 6);
            try
            {
                var data = Native.g_variant_get_fixed_array(array, out var length, 1);
                if (length > 256 * 256 * 4) throw new InvalidOperationException("The synthetic notification image exceeds its bound.");
                var pixels = new byte[(int)length]; Marshal.Copy(data, pixels, 0, pixels.Length);
                return new NotificationImage(Int(value, 0), Int(value, 1), Int(value, 2), Native.g_variant_get_boolean(alpha) != 0,
                    Int(value, 4), Int(value, 5), pixels);
            }
            finally { Native.g_variant_unref(array); Native.g_variant_unref(alpha); }
        }
        finally { Native.g_variant_unref(value); }
    }
    private static void Return(nint invocation, string value)
    { var parsed = Parse(value); try { Native.g_dbus_method_invocation_return_value(invocation, parsed); } finally { Native.g_variant_unref(parsed); } }
    private static void Emit(nint connection, string path, string iface, string member, string value)
    {
        var parsed = Parse(value);
        try
        {
            if (Native.g_dbus_connection_emit_signal(connection, null, path, iface, member, parsed, out var error) == 0) throw Error(error);
            if (Native.g_dbus_connection_flush_sync(connection, 0, out error) == 0) throw Error(error);
        }
        finally { Native.g_variant_unref(parsed); }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return; disposed = true;
        stopped.Set();
        var joined = false;
        try
        {
            joined = await Task.Run(() => server.Join(TimeSpan.FromSeconds(10)));
            if (!joined) throw new TimeoutException("Synthetic D-Bus context did not stop.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS", previousAddress);
            var nativeRestored = true;
            if (previousNativeAddress is null) Native.g_unsetenv("DBUS_SESSION_BUS_ADDRESS");
            else nativeRestored = Native.g_setenv("DBUS_SESSION_BUS_ADDRESS", previousNativeAddress, 1) != 0;
            if (!daemon.HasExited) daemon.Kill();
            await daemon.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            daemon.Dispose();
            if (joined) stopped.Dispose();
            if (!nativeRestored) throw new InvalidOperationException("Could not restore the child native bus environment.");
        }
    }

    private const string NotificationXml = """
        <node><interface name="org.freedesktop.Notifications"><method name="GetCapabilities"><arg type="as" direction="out"/></method><method name="Notify"><arg type="s" direction="in"/><arg type="u" direction="in"/><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="s" direction="in"/><arg type="as" direction="in"/><arg type="a{sv}" direction="in"/><arg type="i" direction="in"/><arg type="u" direction="out"/></method></interface></node>
        """;
    private const string PortalXml = """
        <node><interface name="org.freedesktop.portal.GlobalShortcuts"><property name="version" type="u" access="read"/><method name="CreateSession"><arg type="a{sv}" direction="in"/><arg type="o" direction="out"/></method><method name="BindShortcuts"><arg type="o" direction="in"/><arg type="a(sa{sv})" direction="in"/><arg type="s" direction="in"/><arg type="a{sv}" direction="in"/><arg type="o" direction="out"/></method><signal name="Activated"><arg type="o"/><arg type="s"/><arg type="t"/><arg type="a{sv}"/></signal><signal name="Deactivated"><arg type="o"/><arg type="s"/><arg type="t"/><arg type="a{sv}"/></signal></interface></node>
        """;
    private const string SessionXml = """
        <node><interface name="org.freedesktop.portal.Session"><property name="version" type="u" access="read"/><method name="Close"/></interface></node>
        """;
    private const string RequestXml = """
        <node><interface name="org.freedesktop.portal.Request"><method name="Close"/><signal name="Response"><arg type="u"/><arg type="a{sv}"/></signal></interface></node>
        """;

    private static partial class Native
    {
        private const string Gio = "libgio-2.0.so.0", Glib = "libglib-2.0.so.0";
        [LibraryImport(Glib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_getenv(string name);
        [LibraryImport(Glib, StringMarshalling = StringMarshalling.Utf8)] internal static partial int g_setenv(string name, string value, int overwrite);
        [LibraryImport(Glib, StringMarshalling = StringMarshalling.Utf8)] internal static partial void g_unsetenv(string name);
        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_dbus_connection_new_for_address_sync(string address, int flags, nint observer, nint cancellable, out nint error);
        [LibraryImport(Gio)] internal static partial void g_dbus_connection_set_exit_on_close(nint connection, int value);
        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_dbus_connection_call_sync(nint connection, string bus, string path, string iface, string method, nint parameters, nint replyType, int flags, int timeout, nint cancellable, out nint error);
        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_dbus_node_info_new_for_xml(string xml, out nint error);
        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_dbus_node_info_lookup_interface(nint node, string iface);
        [LibraryImport(Gio)] internal static partial void g_dbus_node_info_unref(nint node);
        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial uint g_dbus_connection_register_object(nint connection, string path, nint info, nint table, nint data, nint destroy, out nint error);
        [LibraryImport(Gio)] internal static partial int g_dbus_connection_unregister_object(nint connection, uint id);
        [LibraryImport(Gio)] internal static partial int g_dbus_connection_close_sync(nint connection, nint cancellable, out nint error);
        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial void g_dbus_method_invocation_return_dbus_error(nint invocation, string name, string message);
        [LibraryImport(Gio)] internal static partial void g_dbus_method_invocation_return_value(nint invocation, nint value);
        [LibraryImport(Gio, StringMarshalling = StringMarshalling.Utf8)] internal static partial int g_dbus_connection_emit_signal(nint connection, string? destination, string path, string iface, string signal, nint parameters, out nint error);
        [LibraryImport(Gio)] internal static partial int g_dbus_connection_flush_sync(nint connection, nint cancellable, out nint error);
        [LibraryImport(Glib)] internal static partial nint g_main_context_new();
        [LibraryImport(Glib)] internal static partial void g_main_context_push_thread_default(nint context);
        [LibraryImport(Glib)] internal static partial void g_main_context_pop_thread_default(nint context);
        [LibraryImport(Glib)] internal static partial int g_main_context_iteration(nint context, int mayBlock);
        [LibraryImport(Glib)] internal static partial void g_main_context_unref(nint context);
        [LibraryImport(Glib)] internal static partial void g_error_free(nint error);
        [LibraryImport("libgobject-2.0.so.0")] internal static partial void g_object_unref(nint value);
        [LibraryImport(Glib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_variant_parse(nint type, string value, nint limit, nint end, out nint error);
        [LibraryImport(Glib)] internal static partial nint g_variant_ref_sink(nint value);
        [LibraryImport(Glib)] internal static partial void g_variant_unref(nint value);
        [LibraryImport(Glib)] internal static partial nint g_variant_get_child_value(nint value, nuint index);
        [LibraryImport(Glib)] internal static partial nint g_variant_get_string(nint value, out nuint length);
        [LibraryImport(Glib)] internal static partial uint g_variant_get_uint32(nint value);
        [LibraryImport(Glib)] internal static partial int g_variant_get_int32(nint value);
        [LibraryImport(Glib)] internal static partial int g_variant_get_boolean(nint value);
        [LibraryImport(Glib)] internal static partial nint g_variant_get_fixed_array(nint value, out nuint count, nuint elementSize);
        [LibraryImport(Glib)] internal static partial nuint g_variant_n_children(nint value);
        [LibraryImport(Glib, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_variant_lookup_value(nint dictionary, string name, nint type);
    }
}
