using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

public sealed record DesktopServiceCapabilities(bool Menus, bool MenuAccelerators, bool Tray,
    bool GlobalHotkeyActivation, bool GlobalHotkeyRelease, bool ClipboardText, bool ClipboardHtml,
    bool FileDialogs, bool MessageDialogs, bool ClipboardImage = false, bool Notifications = false,
    bool ImageDecoding = false, bool Paths = false, bool ClipboardClear = false);

/// <summary>
/// Direct Windows desktop services. Construct, mutate and dispose on the owning dispatcher.
/// Registers accelerators with the dispatcher's native message-filter registry when available.
/// </summary>
public sealed unsafe partial class WindowsDesktopServices : IDesktopServices
{
    private const nuint SubclassId = 0x4E575653;
    private const uint TrayMessage = 0x8000 + 0x315;
    private const uint TrayCancelMessage = 0x8000 + 0x317;
    private static long nextBrokerIdentity;
    private readonly nuint brokerIdentity = AllocateBrokerIdentity();
    private static readonly ConcurrentDictionary<nint, WindowsDesktopServices> Owners = new();
    private readonly IUiDispatcher dispatcher;
    private readonly WindowsMenuDriver menus;
    private readonly Dictionary<int, ShortcutRegistration> hotkeys = [];
    private readonly Dictionary<uint, WindowsTrayIcon> trays = [];
    private readonly uint taskbarCreated;
    private IDisposable? messageFilter;
    private nint window;
    private int nextHotkey;
    private static int nextTrayId;
    private volatile bool disposed;
    private int serviceStopping;
    private bool disposing;
    private bool activeTrayMenu;

    public WindowsDesktopServices(IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows desktop services require Windows.");
        this.dispatcher = dispatcher;
        VerifyAccess();
        menus = new WindowsMenuDriver(ShowMenuAbout, dispatcher);
        Menus = new DesktopMenus(dispatcher, menus);
        Menus.PreparingChange += preview =>
        {
            foreach (var tray in trays.Values)
                if (tray.Menu is { } menu) ValidateTrayMenu(preview(menu));
        };
        taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        if (taskbarCreated == 0) throw WindowsMenuDriver.LastError("RegisterWindowMessage");
        window = CreateWindowExW(0, "STATIC", "", 0x80000000, 0, 0, 0, 0, 0, 0, 0, 0);
        if (window == 0) throw WindowsMenuDriver.LastError("CreateWindowEx");
        Owners.TryAdd(window, this);
        if (!SetWindowSubclass(window, &WindowProc, SubclassId, 0))
        {
            Owners.TryRemove(window, out _);
            DestroyWindow(window);
            window = 0;
            throw WindowsMenuDriver.LastError("SetWindowSubclass");
        }
        try { messageFilter = (dispatcher as INativeMessageFilterSource)?.NativeMessageFilters?.Register((target, message, wParam, lParam) =>
            !disposed && Volatile.Read(ref serviceStopping) == 0 && menus.PreTranslateMessage(target, message, wParam, lParam)); }
        catch
        {
            RemoveWindowSubclass(window, &WindowProc, SubclassId); Owners.TryRemove(window, out _);
            DestroyWindow(window); window = 0; Menus.Dispose(); throw;
        }
    }

    public static DesktopServiceCapabilities Capabilities { get; } =
        new(true, true, true, true, true, true, true, true, true, true, true, true, true, true);
    public DesktopMenus Menus { get; }
    public DesktopServiceCapabilities SupportedCapabilities => Capabilities with { MenuAccelerators = messageFilter is not null };
    IReadOnlyList<IDesktopShortcutRegistration> IDesktopServices.RegisterShortcuts(params Shortcut[] shortcuts) => RegisterShortcuts(shortcuts);

    public IDesktopTrayIcon CreateTrayIcon(TrayIconOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.MenuPolicy)) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.Icon is not null && options.IconFile is not null) throw new ArgumentException("Choose a pixel icon or an icon file.", nameof(options));
        if (options.Icon is null) return CreateTrayIcon(options.Tooltip, options.IconFile, options.Menu, options.MenuPolicy);
        VerifyAccess();
        ValidateTooltip(options.Tooltip);
        if (options.Menu is not null) ValidateTrayMenu(Menus.Build(options.Menu));
        var nativeId = AllocateTrayId();
        var icon = WindowsImages.CreateIcon(options.Icon);
        var tray = new WindowsTrayIcon(this, nativeId, icon, options.Tooltip, options.Menu, options.MenuPolicy);
        try { AddTrayRegistration(tray); tray.DesiredVisible = true; trays.Add(tray.NativeId, tray); return tray; }
        catch { if (!tray.NativePresent) DestroyIcon(icon); throw; }
    }
    public ValueTask<IReadOnlyList<IDesktopShortcutRegistration>> RegisterShortcutsAsync(IReadOnlyList<Shortcut> shortcuts,
        INativeWindowHandle? parent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(shortcuts);
        return dispatcher.InvokeAsync<IReadOnlyList<IDesktopShortcutRegistration>>(
            () => RegisterShortcuts(shortcuts.ToArray()).Cast<IDesktopShortcutRegistration>().ToArray(), cancellationToken);
    }

    /// <summary>Run from the owning native event loop before TranslateMessage/DispatchMessage.</summary>
    public bool PreTranslateMessage(nint target, uint message, nuint wParam, nint lParam)
    {
        VerifyAccess();
        return menus.PreTranslateMessage(target, message, wParam, lParam);
    }

    /// <summary>Register a batch atomically. A conflict unregisters every hotkey acquired by this call.</summary>
    public IReadOnlyList<ShortcutRegistration> RegisterShortcuts(params Shortcut[] shortcuts)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(shortcuts);
        static (ShortcutKey, ShortcutModifiers) Identity(Shortcut s) => (s.Key, WindowsShortcutKeys.Modifiers(s));
        if (shortcuts.Select(Identity).Distinct().Count() != shortcuts.Length) throw new ArgumentException("A batch contains duplicate shortcuts.", nameof(shortcuts));
        if (shortcuts.Any(s => s.Key == ShortcutKey.None)) throw new ArgumentException("Every shortcut needs a key.", nameof(shortcuts));
        if (shortcuts.Any(s => hotkeys.Values.Any(h => Identity(h.Shortcut) == Identity(s)))) throw new InvalidOperationException("The shortcut is already registered by this service.");
        var acquired = new List<ShortcutRegistration>();
        try
        {
            foreach (var shortcut in shortcuts)
            {
                if (nextHotkey >= 0xBFFF) throw new InvalidOperationException("Windows hotkey IDs are exhausted for this service.");
                var id = ++nextHotkey;
                uint modifiers = 0x4000;
                var effective = WindowsShortcutKeys.Modifiers(shortcut);
                if (effective.HasFlag(ShortcutModifiers.Alt)) modifiers |= 1;
                if (effective.HasFlag(ShortcutModifiers.Control)) modifiers |= 2;
                if (effective.HasFlag(ShortcutModifiers.Shift)) modifiers |= 4;
                if (effective.HasFlag(ShortcutModifiers.Super)) modifiers |= 8;
                if (!RegisterHotKey(window, id, modifiers, WindowsShortcutKeys.VirtualKey(shortcut.Key))) throw WindowsMenuDriver.LastError("RegisterHotKey");
                var lease = new ShortcutRegistration(this, id, shortcut);
                acquired.Add(lease);
                hotkeys.Add(id, lease);
            }
            RebuildKeyboardBindings();
            if (acquired.Count != 0 && keyboardHook is null) keyboardHook = WindowsKeyboardHook.Subscribe(this);
            return acquired.AsReadOnly();
        }
        catch (Exception registrationError)
        {
            var errors = new List<Exception> { registrationError };
            foreach (var lease in acquired)
            {
                try { Unregister(lease); }
                catch (Exception cleanupError) { errors.Add(cleanupError); }
            }
            if (errors.Count > 1) throw new AggregateException("Hotkey registration and rollback failed.", errors);
            throw;
        }
    }

    internal void Unregister(ShortcutRegistration lease)
    {
        VerifyAccess();
        if (lease.Disposed) return;
        if (!UnregisterHotKey(window, lease.NativeId)) throw WindowsMenuDriver.LastError("UnregisterHotKey");
        hotkeys.Remove(lease.NativeId);
        lease.Disposed = true;
        lease.Complete();
        RebuildKeyboardBindings();
        if (hotkeys.Count == 0)
        {
            var hook = keyboardHook;
            keyboardHook = null;
            hook?.Dispose();
        }
    }

    public WindowsTrayIcon CreateTrayIcon(string tooltip, string? iconFile = null, MenuRoot? menu = null, TrayMenuPolicy menuPolicy = TrayMenuPolicy.ContextOnly)
    {
        VerifyAccess();
        if (!Enum.IsDefined(menuPolicy)) throw new ArgumentOutOfRangeException(nameof(menuPolicy));
        ValidateTooltip(tooltip);
        if (menu is not null) ValidateTrayMenu(Menus.Build(menu));
        var nativeId = AllocateTrayId();
        var icon = LoadOwnedIcon(iconFile);
        var tray = new WindowsTrayIcon(this, nativeId, icon, tooltip, menu, menuPolicy);
        try
        {
            tray.MenuReference = menu is null ? null : Menus.Retain(menu);
            AddTrayRegistration(tray);
            tray.DesiredVisible = true;
            trays.Add(tray.NativeId, tray);
            return tray;
        }
        catch { if (!tray.NativePresent) { DestroyIcon(icon); tray.MenuReference?.Dispose(); } throw; }
    }

    internal void UpdateTray(WindowsTrayIcon tray, string tooltip, MenuRoot? menu)
    {
        VerifyTray(tray);
        ValidateTooltip(tooltip);
        if (menu is not null) ValidateTrayMenu(Menus.Build(menu));
        var reference = menu is null ? null : Menus.Retain(menu);
        var old = tray.Tooltip;
        tray.Tooltip = tooltip;
        try { if (tray.DesiredVisible) { if (!tray.Registered) AddTrayRegistration(tray); else Notify(tray, 1); } }
        catch { tray.Tooltip = old; reference?.Dispose(); throw; }
        tray.Menu = menu;
        var retired = tray.MenuReference;
        tray.MenuReference = reference;
        retired?.Dispose();
    }

    internal void SetTrayVisible(WindowsTrayIcon tray, bool visible)
    {
        VerifyTray(tray);
        if (!visible && tray.NativePresent && !tray.Registered) { Notify(tray, 2); tray.NativePresent = false; }
        tray.Visibility.SetVisible(visible, () => AddTrayRegistration(tray), () => { Notify(tray, 2); tray.NativePresent = false; });
        if (!visible) tray.InvalidateInteraction();
    }

    internal void SetTrayIcon(WindowsTrayIcon tray, string? iconFile)
    {
        VerifyTray(tray);
        var replacement = LoadOwnedIcon(iconFile);
        var old = tray.Icon;
        tray.Icon = replacement;
        try { if (tray.DesiredVisible) { if (!tray.Registered) AddTrayRegistration(tray); else Notify(tray, 1); } }
        catch { tray.Icon = old; DestroyIcon(replacement); throw; }
        DestroyIcon(old);
    }

    internal void SetTrayPixels(WindowsTrayIcon tray, PixelBuffer pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        VerifyTray(tray);
        var replacement = WindowsImages.CreateIcon(pixels);
        var old = tray.Icon;
        tray.Icon = replacement;
        try { if (tray.DesiredVisible) { if (!tray.Registered) AddTrayRegistration(tray); else Notify(tray, 1); } }
        catch { tray.Icon = old; DestroyIcon(replacement); throw; }
        DestroyIcon(old);
    }

    internal TrayRectangle? GetTrayRectangle(WindowsTrayIcon tray)
    {
        VerifyTray(tray);
        if (!tray.DesiredVisible || !tray.Registered) return null;
        var identifier = new NotifyIconIdentifier { Size = (uint)sizeof(NotifyIconIdentifier), Window = window, Id = tray.NativeId };
        Marshal.ThrowExceptionForHR(Shell_NotifyIconGetRect(ref identifier, out var rect));
        return new TrayRectangle(new PhysicalPoint(rect.Left, rect.Top), new PhysicalSize(rect.Right - rect.Left, rect.Bottom - rect.Top));
    }

    internal void RemoveTray(WindowsTrayIcon tray)
    {
        VerifyTray(tray);
        // On shell failure retain the lease so the caller or service teardown can retry.
        if (tray.NativePresent) Notify(tray, 2);
        trays.Remove(tray.NativeId);
        tray.Disposed = true;
        tray.DesiredVisible = false;
        tray.Registered = false;
        tray.NativePresent = false;
        tray.InvalidateInteraction();
        tray.MenuReference?.Dispose(); tray.MenuReference = null;
        DestroyIcon(tray.Icon);
    }

    private void VerifyTray(WindowsTrayIcon tray)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(tray.Disposed, tray);
    }

    private void Notify(WindowsTrayIcon tray, uint operation)
    {
        var data = new NotifyIconData
        {
            Size = (uint)sizeof(NotifyIconData), Window = window, Id = tray.NativeId,
            Flags = 1 | 2 | 4 | 0x80, CallbackMessage = TrayMessage, Icon = tray.Icon,
            TimeoutOrVersion = operation == 4 ? 4u : 0
        };
        for (var i = 0; i < tray.Tooltip.Length; i++) data.Tip[i] = tray.Tooltip[i];
        if (!Shell_NotifyIconW(operation, ref data)) throw WindowsMenuDriver.LastError("Shell_NotifyIcon");
    }

    private void AddTrayRegistration(WindowsTrayIcon tray)
    {
        if (tray.NativePresent) { Notify(tray, 2); tray.NativePresent = false; tray.Registered = false; }
        Notify(tray, 0);
        tray.NativePresent = true;
        try { Notify(tray, 4); tray.Registered = true; }
        catch (Exception failure)
        {
            tray.Registered = false;
            try { Notify(tray, 2); tray.NativePresent = false; }
            catch (Exception cleanup)
            {
                trays.TryAdd(tray.NativeId, tray); // Retain ownership until service teardown can retry deletion.
                throw new AggregateException("Tray version setup and registration rollback failed.", failure, cleanup);
            }
            throw;
        }
        tray.InvalidateInteraction();
    }

    private void ShowTrayMenu(WindowsTrayIcon tray, PhysicalPoint point)
    {
        if (tray.Menu is null || tray.Disposed || !tray.DesiredVisible || !tray.Registered || Volatile.Read(ref serviceStopping) != 0) return;
        var snapshot = Menus.Build(tray.Menu);
        using var reference = Menus.Retain(tray.Menu, snapshot);
        using var native = menus.Prepare(snapshot, true);
        SetForegroundWindow(window);
        uint selected;
        activeTrayMenu = true;
        try { selected = TrackPopupMenuEx(native.Menu, 0x100 | 0x80 | 0x02, point.X, point.Y, window, 0); }
        finally { activeTrayMenu = false; }
        var trackingError = Marshal.GetLastPInvokeError();
        PostMessageW(window, 0, 0, 0);
        if (tray.Registered && !tray.Disposed && Volatile.Read(ref serviceStopping) == 0)
            try { Notify(tray, 3); } catch (Exception error) { tray.ReportShellError(error); }
        if (selected == 0 && trackingError != 0) throw new System.ComponentModel.Win32Exception(trackingError, "TrackPopupMenuEx failed.");
        if (selected != 0 && Volatile.Read(ref serviceStopping) == 0) menus.ExecuteCommand(native, selected, window);
    }

    private static void ValidateTrayMenu(MenuSnapshot snapshot)
    {
        static void Validate(MenuEntry item)
        {
            if (item.Options.Action is not (MenuAction.None or MenuAction.Quit or MenuAction.BringAllToFront))
                throw new NotSupportedException("A tray menu has no owning window for this native action.");
            foreach (var child in item.Children) Validate(child);
        }
        foreach (var item in snapshot.Items) Validate(item);
    }

    private void RecoverTrayIcons()
    {
        foreach (var tray in trays.Values.ToArray())
        {
            tray.Registered = false;
            tray.NativePresent = false;
            tray.InvalidateInteraction();
            if (!tray.DesiredVisible || tray.Disposed) continue;
            try { AddTrayRegistration(tray); }
            catch (Exception failure) { tray.ReportShellError(failure); }
        }
    }

    private void Queue(Action action)
    {
        using var execution = UiExecutionContext.Suppress();
        dispatcher.Post(() => { if (!disposed && Volatile.Read(ref serviceStopping) == 0) action(); });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        try
        {
            if (Owners.TryGetValue(window, out var owner))
            {
                if (message == WindowsDialogManager.CancelMessage) { WindowsDialogManager.Cancel(wParam); return 0; }
                if (message == 0x113 && WindowsDialogManager.RetryCancel(window, wParam)) return 0;
                if (message == TrayCancelMessage)
                {
                    if (wParam == owner.brokerIdentity && owner.activeTrayMenu) EndMenu();
                    return 0;
                }
                if (message == owner.taskbarCreated) { owner.Queue(owner.RecoverTrayIcons); return 0; }
                // The installed native keyboard hook owns press/release ordering.
                // RegisterHotKey is still the OS conflict reservation; do not duplicate its press message.
                if (message == 0x312) return 0;
                if (message == TrayMessage) { owner.HandleTrayMessage(wParam, lParam); return 0; }
            }
        }
        catch { /* Dispatcher shutdown and managed exceptions never cross the native callback. */ }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    internal void VerifyAccess()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref serviceStopping) != 0 && !disposing) throw new ObjectDisposedException(nameof(WindowsDesktopServices));
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("Desktop service operations must run on the owning UI dispatcher.");
    }

    public void Dispose()
    {
        if (disposed) return;
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("Dispose must run on the owning UI dispatcher; use DisposeAsync from another thread.");
        if (activeTrayMenu) throw new InvalidOperationException("A native tray menu is active. Await DisposeAsync to cancel it before teardown.");
        if (dialogs?.Active == true) throw new InvalidOperationException("A native dialog is active. Await DisposeAsync to cancel it before teardown.");
        Interlocked.Exchange(ref serviceStopping, 1);
        dialogs?.Stop();
        disposing = true;
        var errors = new List<Exception>();
        foreach (var tray in trays.Values.ToArray())
            try { RemoveTray(tray); } catch (Exception error) { errors.Add(error); }
        foreach (var lease in hotkeys.Values.ToArray())
            try { Unregister(lease); } catch (Exception error) { errors.Add(error); }
        try { Menus.Dispose(); } catch (Exception error) { errors.Add(error); }
        try { messageFilter?.Dispose(); messageFilter = null; } catch (Exception error) { errors.Add(error); }
        RemoveWindowSubclass(window, &WindowProc, SubclassId);
        Owners.TryRemove(window, out _);
        if (!DestroyWindow(window)) errors.Add(WindowsMenuDriver.LastError("DestroyWindow"));
        else
        {
            foreach (var tray in trays.Values)
            {
                tray.Disposed = true; tray.DesiredVisible = false; tray.Registered = false; tray.NativePresent = false;
                tray.InvalidateInteraction(); DestroyIcon(tray.Icon);
                tray.MenuReference?.Dispose(); tray.MenuReference = null;
            }
            trays.Clear();
        }
        // Destruction of the hotkey HWND unregisters any leases whose explicit release failed.
        foreach (var lease in hotkeys.Values) { lease.Disposed = true; lease.Complete(); }
        hotkeys.Clear();
        keyboardBindings.Clear();
        try { keyboardHook?.Dispose(); keyboardHook = null; } catch (Exception error) { errors.Add(error); }
        window = 0;
        disposed = true;
        if (errors.Count != 0) throw new AggregateException("One or more desktop resources failed to close.", errors);
    }

    private static void ValidateTooltip(string tooltip)
    {
        ArgumentNullException.ThrowIfNull(tooltip);
        if (tooltip.Length > 127 || tooltip.Contains('\0')) throw new ArgumentException("Tray tooltip must contain at most 127 UTF-16 characters and no NUL.", nameof(tooltip));
    }

    private static nuint AllocateBrokerIdentity()
    {
        while (true)
        {
            var previous = Volatile.Read(ref nextBrokerIdentity);
            if (previous == uint.MaxValue) throw new InvalidOperationException("Desktop broker identities are exhausted.");
            if (Interlocked.CompareExchange(ref nextBrokerIdentity, previous + 1, previous) == previous)
                return (nuint)(((ulong)(uint)Environment.ProcessId << 32) | (ulong)(previous + 1));
        }
    }

    private static uint AllocateTrayId()
    {
        while (true)
        {
            var previous = Volatile.Read(ref nextTrayId);
            if (previous == ushort.MaxValue) throw new InvalidOperationException("Version 4 tray IDs are exhausted for this process.");
            if (Interlocked.CompareExchange(ref nextTrayId, previous + 1, previous) == previous) return (uint)(previous + 1);
        }
    }

    private static nint LoadOwnedIcon(string? path)
    {
        var icon = path is null ? CopyIcon(LoadIconW(0, (nint)32512)) : LoadImageW(0, path, 1, 0, 0, 0x10 | 0x40);
        if (icon == 0) throw WindowsMenuDriver.LastError("LoadIcon");
        return icon;
    }

    internal nint MessageWindow => window;
    internal uint TaskbarCreatedMessage => taskbarCreated;
    internal const uint NativeTrayMessage = TrayMessage;
    internal const uint NativeTrayCancelMessage = TrayCancelMessage;
    internal nuint NativeBrokerIdentity => brokerIdentity;
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rectangle { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct NotifyIconIdentifier { public uint Size; public nint Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size; public nint Window; public uint Id; public uint Flags; public uint CallbackMessage; public nint Icon;
        public fixed char Tip[128]; public uint State; public uint StateMask; public fixed char Info[256];
        public uint TimeoutOrVersion; public fixed char InfoTitle[64]; public uint InfoFlags; public Guid Guid; public nint BalloonIcon;
    }
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint extended, string @class, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial uint RegisterWindowMessageW(string message);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UnregisterHotKey(nint window, int id);
    [LibraryImport("shell32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
    [LibraryImport("shell32")] private static partial int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out Rectangle rectangle);
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial nint LoadImageW(nint instance, string path, uint type, int width, int height, uint flags);
    [LibraryImport("user32", SetLastError = true)] private static partial nint CopyIcon(nint icon);
    [LibraryImport("user32", SetLastError = true)] private static partial nint LoadIconW(nint instance, nint name);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyIcon(nint icon);
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32", SetLastError = true)] private static partial uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool EndMenu();
    [LibraryImport("user32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("comctl32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id, nuint data);
    [LibraryImport("comctl32")] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> callback, nuint id);
    [LibraryImport("comctl32")] private static partial nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}

public sealed class ShortcutRegistration : IDesktopShortcutRegistration
{
    private readonly WindowsDesktopServices owner;
    internal ShortcutRegistration(WindowsDesktopServices owner, int nativeId, Shortcut shortcut)
        => (this.owner, NativeId, Shortcut) = (owner, nativeId, shortcut);
    internal int NativeId { get; }
    internal bool Disposed { get; set; }
    internal bool Pressed { get; set; }
    internal uint ScanCode { get; set; }
    internal uint KeyFlags { get; set; }
    private readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Completes when disposed, or faults if native event delivery can no longer be guaranteed.</summary>
    public Task Completion => completion.Task;
    public Exception? Failure { get; private set; }
    internal void Fail(Exception error) { Failure ??= error; completion.TrySetException(error); }
    internal void Complete() => completion.TrySetResult(true);
    public Shortcut Shortcut { get; }
    public event Action? Activated;
    public event Action? Released;
    internal void RaiseActivated() => Activated?.Invoke();
    internal void RaiseReleased() => Released?.Invoke();
    public void Dispose() { if (!Disposed) owner.Unregister(this); }
}

public enum TrayActivation { LeftClick, RightClick, DoubleClick }

public sealed record TrayCapabilities(bool Tooltip, bool Icon, bool Visibility, bool Click,
    bool Rectangle, bool RemoveMenu);

/// <summary>Owned HICON and shell registration; supports tooltip, icon, visibility, right-click menu and click activation.</summary>
public sealed partial class WindowsTrayIcon : IInteractiveDesktopTrayIcon
{
    private readonly WindowsDesktopServices owner;
    internal WindowsTrayIcon(WindowsDesktopServices owner, uint id, nint icon, string tooltip, MenuRoot? menu, TrayMenuPolicy policy)
        => (this.owner, NativeId, Icon, Tooltip, Menu, MenuPolicy) = (owner, id, icon, tooltip, menu, policy);
    internal uint NativeId { get; }
    internal nint Icon { get; set; }
    internal string Tooltip { get; set; }
    internal MenuRoot? Menu { get; set; }
    internal IDisposable? MenuReference { get; set; }
    internal bool Disposed { get; set; }
    internal WindowsTrayVisibility Visibility { get; } = new();
    internal bool DesiredVisible { get => Visibility.Desired; set => Visibility.Desired = value; }
    internal bool Registered { get => Visibility.Registered; set => Visibility.Registered = value; }
    internal bool NativePresent { get; set; }
    internal TrayMenuPolicy MenuPolicy { get; set; }
    public static TrayCapabilities Capabilities { get; } = new(true, true, true, true, true, true);
    public event Action<TrayActivation>? Activated;
    public event Action<Exception>? ShellError;
    public void Update(string tooltip, MenuRoot? menu = null) => owner.UpdateTray(this, tooltip, menu);
    public void SetVisible(bool visible) => owner.SetTrayVisible(this, visible);
    public void SetIconFile(string? iconFile) => owner.SetTrayIcon(this, iconFile);
    public void SetIcon(PixelBuffer pixels) => owner.SetTrayPixels(this, pixels);
    public TrayRectangle? GetRectangle() => owner.GetTrayRectangle(this);
    internal void RaiseActivated(TrayActivation activation) => Activated?.Invoke(activation);
    internal void ReportShellError(Exception error) => ShellError?.Invoke(error);
    public void Dispose() { if (!Disposed) owner.RemoveTray(this); }
}
