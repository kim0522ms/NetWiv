using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed partial class LinuxDesktopServices
{
    private LinuxXcbShortcuts? shortcuts;
    public IReadOnlyList<IDesktopShortcutRegistration> RegisterShortcuts(params Shortcut[] values)
    {
        VerifyAccess();
        if (DisplayBackend != "GdkX11Display") throw new NotSupportedException("Native Wayland shortcuts require the asynchronous GlobalShortcuts portal.");
        if (values.Distinct().Count() != values.Length) throw new ArgumentException("A shortcut batch contains duplicates.", nameof(values));
        shortcuts ??= new LinuxXcbShortcuts(dispatcher);
        return shortcuts.Register(values.Select(value => (value, LinuxMenuDriver.Resolve(value))).ToArray());
    }
}

// A dedicated XCB connection owns checked grabs. No process-global Xlib error handler is replaced.
internal sealed class LinuxXcbShortcuts : IDisposable
{
    internal static bool Available
    {
        get
        {
            if (!NativeLibrary.TryLoad("libxcb.so.1", out var xcb)) return false;
            NativeLibrary.Free(xcb);
            if (!NativeLibrary.TryLoad("libxcb-keysyms.so.1", out var symbols)) return false;
            NativeLibrary.Free(symbols); return true;
        }
    }
    private readonly IUiDispatcher dispatcher;
    private sealed record Command(Action Run, Action<Exception> Reject);
    private readonly ConcurrentQueue<Command> commands = new();
    private readonly object admission = new();
    private readonly Thread thread;
    private readonly int wake;
    private readonly Dictionary<Shortcut, Registration> registrations = [];
    private nint connection, symbols;
    private uint root;
    private ushort numLock;
    private volatile bool stopping, disposed;
    private Exception? failure;
    internal LinuxXcbShortcuts(IUiDispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        wake = LinuxXcbNative.eventfd(0, 0x800 | 0x80000);
        if (wake < 0) throw new IOException("Could not create the shortcut event wake.");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "NetWiv X11 shortcuts" };
        thread.Start();
        try { ready.Task.GetAwaiter().GetResult(); }
        catch { thread.Join(); LinuxXcbNative.close(wake); throw; }
    }
    internal IReadOnlyList<IDesktopShortcutRegistration> Register((Shortcut Shortcut, (uint Key, uint Modifiers) Native)[] values) => OnOwner(() =>
    {
        var requested = values.Select(value => (value.Native.Key, Modifiers: (ushort)((value.Native.Modifiers & ~(1u << 26)) | ((value.Native.Modifiers & (1u << 26)) != 0 ? 64u : 0)))).ToArray();
        if (requested.Distinct().Count() != requested.Length || requested.Any(value => registrations.Values.Any(existing => existing.Key == value.Key && existing.Modifiers == value.Modifiers)))
            throw new InvalidOperationException("Shortcut modifiers resolve to an existing Linux trigger.");
        List<Registration> acquired = [];
        try
        {
            foreach (var value in values)
            {
                if (registrations.ContainsKey(value.Shortcut)) throw new InvalidOperationException("The shortcut is already registered.");
                var modifiers = (ushort)((value.Native.Modifiers & ~(1u << 26)) | ((value.Native.Modifiers & (1u << 26)) != 0 ? 64u : 0));
                var lease = new Registration(this, value.Shortcut, value.Native.Key, modifiers);
                Grab(lease);
                registrations.Add(value.Shortcut, lease);
                acquired.Add(lease);
            }
            return (IReadOnlyList<IDesktopShortcutRegistration>)acquired.AsReadOnly();
        }
        catch
        {
            foreach (var lease in acquired) { Ungrab(lease); registrations.Remove(lease.Shortcut); lease.Disposed = true; }
            throw;
        }
    });
    private unsafe void Run(TaskCompletionSource ready)
    {
        using var scope = UiExecutionContext.Suppress();
        try
        {
            connection = LinuxXcbNative.xcb_connect(0, out var screenIndex);
            if (connection == 0 || LinuxXcbNative.xcb_connection_has_error(connection) != 0) throw new IOException("The X11 shortcut connection failed.");
            var iterator = LinuxXcbNative.xcb_setup_roots_iterator(LinuxXcbNative.xcb_get_setup(connection));
            for (var index = 0; index < screenIndex; index++) LinuxXcbNative.xcb_screen_next(ref iterator);
            root = (uint)Marshal.ReadInt32(iterator.Data);
            symbols = LinuxXcbNative.xcb_key_symbols_alloc(connection);
            if (symbols == 0) throw new IOException("The X11 keyboard map is unavailable.");
            numLock = FindNumLock();
            ready.TrySetResult();
            var poll = stackalloc LinuxXcbNative.PollFd[2];
            poll[0] = new() { Fd = wake, Events = 1 };
            poll[1] = new() { Fd = LinuxXcbNative.xcb_get_file_descriptor(connection), Events = 1 };
            while (!stopping)
            {
                while (commands.TryDequeue(out var command)) command.Run();
                var ev = LinuxXcbNative.xcb_poll_for_event(connection);
                while (ev != 0)
                {
                    var next = LinuxXcbNative.xcb_poll_for_event(connection);
                    try
                    {
                        // Core X11 repeat synthesizes a release/press pair with the same timestamp.
                        if ((Marshal.ReadByte(ev) & 0x7f) == 3 && next != 0 && (Marshal.ReadByte(next) & 0x7f) == 2
                            && Marshal.ReadByte(ev, 1) == Marshal.ReadByte(next, 1) && Marshal.ReadInt32(ev, 4) == Marshal.ReadInt32(next, 4))
                        { LinuxXcbNative.free(next); next = LinuxXcbNative.xcb_poll_for_event(connection); }
                        else HandleEvent(ev);
                    }
                    finally { LinuxXcbNative.free(ev); }
                    // MappingNotify performs synchronous XCB requests. They can drain the
                    // socket into XCB's event queue after the lookahead above.
                    ev = next != 0 ? next : LinuxXcbNative.xcb_poll_for_event(connection);
                }
                if (stopping) break;
                if (LinuxXcbNative.poll((nint)poll, 2, -1) < 0) continue;
                if ((poll[0].Revents & 1) != 0) { ulong value; LinuxXcbNative.read(wake, (nint)(&value), 8); }
                if ((poll[1].Revents & (8 | 16 | 32)) != 0) throw new IOException("The X11 shortcut connection closed.");
            }
        }
        catch (Exception error) { failure = error; ready.TrySetException(error); }
        finally
        {
            lock (admission)
            {
                stopping = true;
                while (commands.TryDequeue(out var command)) command.Reject(failure ?? new ObjectDisposedException(nameof(LinuxXcbShortcuts)));
            }
            foreach (var registration in registrations.Values) { Ungrab(registration); registration.Disposed = true; }
            registrations.Clear();
            if (symbols != 0) LinuxXcbNative.xcb_key_symbols_free(symbols);
            if (connection != 0) LinuxXcbNative.xcb_disconnect(connection);
        }
    }
    private void HandleEvent(nint ev)
    {
        var type = Marshal.ReadByte(ev) & 0x7f;
        if (type == 34)
        {
            foreach (var lease in registrations.Values) Ungrab(lease);
            LinuxXcbNative.xcb_refresh_keyboard_mapping(symbols, ev);
            numLock = FindNumLock();
            foreach (var lease in registrations.Values) Grab(lease);
            return;
        }
        if (type is not (2 or 3)) return;
        var key = Marshal.ReadByte(ev, 1);
        var state = (ushort)Marshal.ReadInt16(ev, 28);
        state &= (ushort)~(numLock | 2);
        foreach (var lease in registrations.Values)
        {
            if (lease.Disposed || !lease.Codes.Contains(key)) continue;
            if (type == 3) { if (lease.Held) dispatcher.PostSystem(lease.NotifyReleased); lease.Held = false; }
            else if (lease.Modifiers != state) continue;
            else if (!lease.Held)
            {
                lease.Held = true;
                dispatcher.PostSystem(lease.Notify);
            }
        }
    }
    private unsafe ushort FindNumLock()
    {
        var codes = LinuxXcbNative.xcb_key_symbols_get_keycode(symbols, 0xff7f);
        var reply = LinuxXcbNative.xcb_get_modifier_mapping_reply(connection, LinuxXcbNative.xcb_get_modifier_mapping(connection), out var error);
        try
        {
            if (error != 0 || reply == 0 || codes == 0) return 0;
            var count = Marshal.ReadByte(reply, 8);
            var map = LinuxXcbNative.xcb_get_modifier_mapping_keycodes(reply);
            for (var index = 0; Marshal.ReadByte(codes, index) != 0; index++)
                for (var modifier = 0; modifier < 8; modifier++) for (var slot = 0; slot < count; slot++)
                    if (Marshal.ReadByte(map, modifier * count + slot) == Marshal.ReadByte(codes, index)) return (ushort)(1 << modifier);
            return 0;
        }
        finally { if (codes != 0) LinuxXcbNative.free(codes); if (reply != 0) LinuxXcbNative.free(reply); if (error != 0) LinuxXcbNative.free(error); }
    }
    private void Grab(Registration lease)
    {
        var codes = LinuxXcbNative.xcb_key_symbols_get_keycode(symbols, lease.Key);
        if (codes == 0) throw new NotSupportedException("The shortcut has no key in the active keyboard map.");
        lease.Codes.Clear();
        try { for (var index = 0; Marshal.ReadByte(codes, index) != 0; index++) lease.Codes.Add(Marshal.ReadByte(codes, index)); }
        finally { LinuxXcbNative.free(codes); }
        if (lease.Codes.Count == 0) throw new NotSupportedException("The shortcut has no physical mapping.");
        try
        {
            foreach (var code in lease.Codes) foreach (var locks in new ushort[] { 0, 2, numLock, (ushort)(2 | numLock) }.Distinct())
            {
                var error = LinuxXcbNative.xcb_request_check(connection, LinuxXcbNative.xcb_grab_key_checked(connection, 0, root, (ushort)(lease.Modifiers | locks), code, 1, 1));
                if (error != 0) { LinuxXcbNative.free(error); throw new InvalidOperationException("The shortcut is already grabbed by another X11 client."); }
            }
            LinuxXcbNative.xcb_flush(connection);
        }
        catch { Ungrab(lease); throw; }
    }
    private void Ungrab(Registration lease)
    {
        if (connection == 0) return;
        foreach (var code in lease.Codes) foreach (var locks in new ushort[] { 0, 2, numLock, (ushort)(2 | numLock) }.Distinct())
            LinuxXcbNative.xcb_ungrab_key(connection, code, root, (ushort)(lease.Modifiers | locks));
        LinuxXcbNative.xcb_flush(connection);
        lease.Held = false;
    }
    private unsafe T OnOwner<T>(Func<T> work)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (admission)
        {
            if (failure is { } error) throw new IOException("The X11 shortcut owner failed.", error);
            ObjectDisposedException.ThrowIf(disposed || stopping, this);
            commands.Enqueue(new(() => { try { result.TrySetResult(work()); } catch (Exception error) { result.TrySetException(error); } }, error => result.TrySetException(error)));
            ulong value = 1;
            LinuxXcbNative.write(wake, (nint)(&value), 8);
        }
        return result.Task.GetAwaiter().GetResult();
    }
    public void Dispose()
    {
        if (disposed) return;
        if (!stopping)
        {
            try { OnOwner(() => { stopping = true; return true; }); }
            catch (Exception) when (failure is not null || stopping) { }
        }
        thread.Join(); LinuxXcbNative.close(wake); disposed = true;
    }
    private sealed class Registration(LinuxXcbShortcuts owner, Shortcut shortcut, uint key, ushort modifiers) : IDesktopShortcutRegistration
    {
        public Shortcut Shortcut { get; } = shortcut;
        internal uint Key { get; } = key;
        internal ushort Modifiers { get; } = modifiers;
        internal HashSet<byte> Codes { get; } = [];
        internal bool Held, Disposed;
        public event Action? Activated;
        public event Action? Released;
        internal void Notify() { using var scope = UiExecutionContext.Suppress(); if (!Disposed && (owner.dispatcher is not QueuedUiDispatcher queue || queue.IsAdmissionOpen)) Activated?.Invoke(); }
        internal void NotifyReleased() { using var scope = UiExecutionContext.Suppress(); if (!Disposed && (owner.dispatcher is not QueuedUiDispatcher queue || queue.IsAdmissionOpen)) Released?.Invoke(); }
        public void Dispose()
        {
            if (Disposed) return;
            owner.OnOwner(() => { owner.Ungrab(this); owner.registrations.Remove(Shortcut); Disposed = true; return true; });
        }
    }
}
internal static partial class LinuxXcbNative
{
    [StructLayout(LayoutKind.Sequential)] internal struct Iterator { internal nint Data; internal int Remaining, Index; }
    [StructLayout(LayoutKind.Sequential)] internal struct PollFd { internal int Fd; internal short Events, Revents; }
    [LibraryImport("libxcb.so.1")] internal static partial nint xcb_connect(nint display, out int screen);
    [LibraryImport("libxcb.so.1")] internal static partial int xcb_connection_has_error(nint connection);
    [LibraryImport("libxcb.so.1")] internal static partial void xcb_disconnect(nint connection);
    [LibraryImport("libxcb.so.1")] internal static partial nint xcb_get_setup(nint connection);
    [LibraryImport("libxcb.so.1")] internal static partial Iterator xcb_setup_roots_iterator(nint setup);
    [LibraryImport("libxcb.so.1")] internal static partial void xcb_screen_next(ref Iterator iterator);
    [LibraryImport("libxcb.so.1")] internal static partial int xcb_get_file_descriptor(nint connection);
    [LibraryImport("libxcb.so.1")] internal static partial nint xcb_poll_for_event(nint connection);
    [LibraryImport("libxcb.so.1")] internal static partial int xcb_flush(nint connection);
    [LibraryImport("libxcb.so.1")] internal static partial uint xcb_grab_key_checked(nint connection, byte ownerEvents, uint window, ushort modifiers, byte key, byte pointerMode, byte keyboardMode);
    [LibraryImport("libxcb.so.1")] internal static partial uint xcb_ungrab_key(nint connection, byte key, uint window, ushort modifiers);
    [LibraryImport("libxcb.so.1")] internal static partial nint xcb_request_check(nint connection, uint cookie);
    [LibraryImport("libxcb.so.1")] internal static partial uint xcb_get_modifier_mapping(nint connection);
    [LibraryImport("libxcb.so.1")] internal static partial nint xcb_get_modifier_mapping_reply(nint connection, uint cookie, out nint error);
    [LibraryImport("libxcb.so.1")] internal static partial nint xcb_get_modifier_mapping_keycodes(nint reply);
    [LibraryImport("libxcb-keysyms.so.1")] internal static partial nint xcb_key_symbols_alloc(nint connection);
    [LibraryImport("libxcb-keysyms.so.1")] internal static partial void xcb_key_symbols_free(nint symbols);
    [LibraryImport("libxcb-keysyms.so.1")] internal static partial nint xcb_key_symbols_get_keycode(nint symbols, uint keysym);
    [LibraryImport("libxcb-keysyms.so.1")] internal static partial int xcb_refresh_keyboard_mapping(nint symbols, nint ev);
    [LibraryImport("libc.so.6")] internal static partial void free(nint ptr);
    [LibraryImport("libc.so.6")] internal static partial int eventfd(uint initial, int flags);
    [LibraryImport("libc.so.6")] internal static partial nint read(int fd, nint data, nuint count);
    [LibraryImport("libc.so.6")] internal static partial nint write(int fd, nint data, nuint count);
    [LibraryImport("libc.so.6")] internal static partial int poll(nint descriptors, nuint count, int timeout);
    [LibraryImport("libc.so.6")] internal static partial int close(int fd);
}
