using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;

namespace NetWiv.Desktop.Services;

/// <summary>AppKit services composed with a running main-thread desktop dispatcher.</summary>
public sealed partial class MacDesktopServices : IDesktopServices
{
    private readonly IUiDispatcher dispatcher;
    private readonly MacMenuDriver menuDriver;
    private readonly Dictionary<long, Action<int>> actions = [];
    private readonly Dictionary<long, MacShortcutRegistration> hotkeys = [];
    private readonly Dictionary<long, MacTrayIcon> trays = [];
    private readonly Dictionary<ulong, PendingOperation> operations = [];
    private GCHandle root;
    private nint sink;
    private long nextAction;
    private ulong nextOperation;
    private volatile bool disposing;
    private bool disposed;
    private Exception? callbackError;
    private bool AcceptsEvents => !disposed && !disposing && dispatcher is not QueuedUiDispatcher { IsAdmissionOpen: false };
    private readonly object nativeGate = new();
    private readonly ConcurrentQueue<Action> emergencyCleanup = new();

    public unsafe MacDesktopServices(IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException("AppKit desktop services require macOS arm64.");
        this.dispatcher = dispatcher;
        VerifyAccess();
        if (MacServiceNative.AbiVersion() != 9 || MacServiceNative.IsMainThread() == 0)
            throw new InvalidOperationException("AppKit services require the matching Apple shim ABI on the process main thread.");
        if (sizeof(MacServiceNative.StatusPointerData) != 64)
            throw new InvalidOperationException("The AppKit status pointer callback layout does not match.");
        root = GCHandle.Alloc(this);
        try
        {
            sink = MacServiceNative.Create(&NativeAction, &NativeCompletion, &NativeFiles, GCHandle.ToIntPtr(root));
            if (sink == 0) throw new InvalidOperationException("AppKit service forwarding initialization failed.");
            menuDriver = new MacMenuDriver(dispatcher);
            Menus = new DesktopMenus(dispatcher, menuDriver);
            menuDriver.RetainAbout = Menus.RetainAbout;
            Menus.PreparingChange += build =>
            {
                foreach (var tray in trays.Values)
                    if (!tray.Disposed && tray.Menu is { } menu)
                        MacMenuDriver.ValidateServices(build(menu).Items, allowServices: false);
            };
        }
        catch
        {
            if (sink != 0) MacServiceNative.Release(sink);
            root.Free();
            throw;
        }
    }

    public static DesktopServiceCapabilities Capabilities { get; } =
        new(true, true, true, true, true, true, true, true, true,
            ClipboardImage: true, Notifications: true, ImageDecoding: true, Paths: true, ClipboardClear: true);
    public DesktopServiceCapabilities SupportedCapabilities => Capabilities;
    public DesktopMenus Menus { get; }

    public IReadOnlyList<MacShortcutRegistration> RegisterShortcuts(params Shortcut[] shortcuts)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(shortcuts);
        var normalized = shortcuts.Select(MacShortcuts.Normalize).ToArray();
        if (normalized.Distinct().Count() != normalized.Length ||
            normalized.Any(shortcut => hotkeys.Values.Any(existing => MacShortcuts.Normalize(existing.Shortcut) == shortcut)))
            throw new ArgumentException("A shortcut is already registered or resolves to a duplicate modifier combination.", nameof(shortcuts));
        var acquired = new List<MacShortcutRegistration>();
        try
        {
            foreach (var shortcut in shortcuts)
            {
                if (nextAction >= uint.MaxValue) throw new InvalidOperationException("Carbon shortcut identifiers are exhausted.");
                var identifier = ++nextAction;
                var native = MacServiceNative.HotkeyRegister(sink, identifier, MacShortcuts.CarbonKey(shortcut.Key),
                    MacShortcuts.CarbonModifiers(shortcut), out var error);
                if (native == 0) throw new InvalidOperationException("Carbon shortcut registration failed with status " + error + ".");
                var registration = new MacShortcutRegistration(this, identifier, native, shortcut);
                hotkeys.Add(identifier, registration);
                actions.Add(identifier, registration.Raise);
                acquired.Add(registration);
            }
            return acquired.AsReadOnly();
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            foreach (var registration in acquired)
            {
                try { Unregister(registration); }
                catch (Exception cleanup) { errors.Add(cleanup); }
            }
            if (errors.Count != 1) throw new AggregateException("Carbon shortcut registration rollback failed.", errors);
            throw;
        }
    }

    IReadOnlyList<IDesktopShortcutRegistration> IDesktopServices.RegisterShortcuts(params Shortcut[] shortcuts) => RegisterShortcuts(shortcuts);
    public async ValueTask<IReadOnlyList<IDesktopShortcutRegistration>> RegisterShortcutsAsync(IReadOnlyList<Shortcut> shortcuts,
        INativeWindowHandle? parent = null, CancellationToken cancellationToken = default) =>
        await dispatcher.InvokeAsync<IReadOnlyList<IDesktopShortcutRegistration>>(() => RegisterShortcuts(shortcuts.ToArray()), cancellationToken).ConfigureAwait(false);

    internal void Unregister(MacShortcutRegistration registration)
    {
        VerifyThread();
        if (registration.Disposed) return;
        var error = MacServiceNative.HotkeyRelease(registration.Native);
        if (error != 0) throw new InvalidOperationException("Carbon shortcut removal failed with status " + error + ".");
        hotkeys.Remove(registration.Identifier);
        actions.Remove(registration.Identifier);
        registration.Disposed = true;
    }

    public unsafe IDesktopTrayIcon CreateTrayIcon(TrayIconOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        VerifyAccess();
        if (!Enum.IsDefined(options.MenuPolicy)) throw new ArgumentOutOfRangeException(nameof(options));
        ValidateText(options.Tooltip, nameof(options));
        if (options.Menu is { } menu) MacMenuDriver.ValidateServices(Menus.Build(menu).Items, allowServices: false);
        var pixels = options.Icon ?? (options.IconFile is { } path ? DecodeImage(File.ReadAllBytes(path)) : null);
        var identifier = checked(++nextAction);
        nint native;
        fixed (byte* data = pixels is null ? ReadOnlySpan<byte>.Empty : pixels.Pixels.Span)
            native = MacServiceNative.StatusCreate(sink, identifier, pixels is null ? "NetWiv" : "", options.Tooltip,
                data, pixels?.Width ?? 0, pixels?.Height ?? 0);
        if (native == 0) throw new InvalidOperationException("AppKit status item creation failed.");
        var tray = new MacTrayIcon(this, identifier, native, options.Tooltip, options.Menu, pixels is null ? "NetWiv" : "", options.MenuPolicy);
        try
        {
            tray.MenuReference = options.Menu is null ? null : Menus.Retain(options.Menu);
            trays.Add(identifier, tray);
            MacMenuDriver.Check(MacServiceNative.StatusPointerSet(native, &NativeTrayPointer, GCHandle.ToIntPtr(root)), "AppKit status pointer forwarding");
            return tray;
        }
        catch
        {
            trays.Remove(identifier);
            MacServiceNative.StatusRelease(native);
            tray.MenuReference?.Dispose();
            throw;
        }
    }

    private void ActivateTray(MacTrayIcon tray, int detail, long generation)
    {
        if (!tray.Interaction.CanDeliver(generation)) return;
        tray.Raise(detail == 2 ? TrayActivation.DoubleClick : detail == 1 ? TrayActivation.RightClick : TrayActivation.LeftClick);
    }

    private void DeliverTrayPointer(MacTrayIcon tray, TrayPointerEvent pointer, long generation)
    {
        if (!tray.Interaction.CanDeliver(generation)) return;
        tray.RaisePointer(pointer);
        if (!AcceptsEvents || !tray.Interaction.CanDeliver(generation) || tray.Menu is null || !MacTrayEvents.OpensMenu(tray.MenuPolicy, pointer)) return;
        var snapshot = Menus.Build(tray.Menu);
        using var reference = Menus.Retain(tray.Menu, snapshot);
        using var popup = menuDriver.Build(snapshot);
        MacMenuDriver.Check(MacServiceNative.StatusPopup(tray.Native, popup.Handle), "AppKit status menu");
    }

    internal void SetTrayMenuPolicy(MacTrayIcon tray, TrayMenuPolicy policy)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(tray.Disposed, tray);
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        if (tray.MenuPolicy != policy) tray.Interaction.Invalidate();
        tray.MenuPolicy = policy;
    }

    internal void UpdateTray(MacTrayIcon tray, string tooltip, MenuRoot? menu, bool visible)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(tray.Disposed, tray);
        ValidateText(tooltip, nameof(tooltip));
        if (menu is not null) MacMenuDriver.ValidateServices(Menus.Build(menu).Items, allowServices: false);
        var reference = menu is null ? null : Menus.Retain(menu);
        if (tray.Visible != visible || !ReferenceEquals(tray.Menu, menu)) tray.Interaction.Invalidate();
        try { MacMenuDriver.Check(MacServiceNative.StatusUpdate(tray.Native, tray.Title, tooltip, 0, visible ? 1 : 0), "AppKit status update"); }
        catch { reference?.Dispose(); throw; }
        tray.Tooltip = tooltip; tray.Menu = menu; tray.Interaction.SetVisible(visible);
        var retired = tray.MenuReference; tray.MenuReference = reference; retired?.Dispose();
    }

    internal unsafe void SetTrayImage(MacTrayIcon tray, PixelBuffer? image)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(tray.Disposed, tray);
        tray.Interaction.Invalidate();
        fixed (byte* pixels = image is null ? ReadOnlySpan<byte>.Empty : image.Pixels.Span)
            MacMenuDriver.Check(MacServiceNative.StatusImage(tray.Native, pixels, image?.Width ?? 0, image?.Height ?? 0), "AppKit status image");
        tray.Title = image is null ? "NetWiv" : "";
        UpdateTray(tray, tray.Tooltip, tray.Menu, tray.Visible);
    }

    internal void RemoveTray(MacTrayIcon tray)
    {
        VerifyThread();
        if (tray.Disposed) return;
        tray.Interaction.Retire();
        trays.Remove(tray.Identifier);
        // StatusRelease consumes and quiesces the native owner even when cleanup reports failure.
        MacTrayEvents.ReleaseConsumedStatus(ref tray.MenuReference, () => MacServiceNative.StatusRelease(tray.Native));
    }
    internal TrayRectangle? GetTrayRectangle(MacTrayIcon tray)
    {
        VerifyAccess();
        ObjectDisposedException.ThrowIf(tray.Disposed, tray);
        if (!tray.Visible) return null;
        MacMenuDriver.Check(MacServiceNative.StatusRectangle(tray.Native, out var x, out var y, out var width, out var height), "AppKit status rectangle");
        return new TrayRectangle(new PhysicalPoint(Round(x), Round(y)), new PhysicalSize(Round(width), Round(height)));
        static int Round(double value) => checked((int)Math.Round(value, MidpointRounding.AwayFromZero));
    }

    /// <summary>Shows application-wide progress on the Dock icon. None restores the icon.</summary>
    public void SetDockProgress(TaskbarProgress progress)
    {
        VerifyAccess();
        ArgumentNullException.ThrowIfNull(progress);
        if (!Enum.IsDefined(progress.State) || !double.IsFinite(progress.Value) || progress.Value is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(progress));
        MacMenuDriver.Check(MacServiceNative.DockProgress(sink, (int)progress.State, progress.Value), "Dock progress");
    }

    private void VerifyThread()
    {
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("AppKit services require the owning UI dispatcher.");
    }
    private void VerifyAccess()
    {
        VerifyThread();
        ObjectDisposedException.ThrowIf(disposed || disposing, this);
        if (callbackError is { } error) throw new InvalidOperationException("An AppKit service callback failed.", error);
    }
    private static void ValidateText(string value, string parameter)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Contains('\0')) throw new ArgumentException("Native text cannot contain NUL.", parameter);
    }
    private static nint ParentHandle(INativeWindowHandle? parent)
    {
        if (parent is null) return 0;
        if (parent.Platform != "macos" || parent.Handle == 0) throw new ArgumentException("The dialog parent must be a live macOS window.", nameof(parent));
        return parent.Handle;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativeAction(nint context, long identifier, int detail)
    {
        using var scope = UiExecutionContext.Suppress();
        var service = (MacDesktopServices)GCHandle.FromIntPtr(context).Target!;
        try
        {
            if (!service.AcceptsEvents) return;
            if (service.trays.TryGetValue(identifier, out var tray))
            {
                var generation = tray.Interaction.Generation;
                service.dispatcher.Post(() =>
                {
                    if (service.AcceptsEvents) service.ActivateTray(tray, detail, generation);
                });
                return;
            }
            service.dispatcher.Post(() =>
            {
                if (service.AcceptsEvents && service.actions.TryGetValue(identifier, out var action)) action(detail);
            });
        }
        catch (InvalidOperationException) when (!service.AcceptsEvents) { }
        catch (Exception error) { service.callbackError = error; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void NativeTrayPointer(nint context, long identifier, MacServiceNative.StatusPointerData* pointer)
    {
        using var scope = UiExecutionContext.Suppress();
        var service = (MacDesktopServices)GCHandle.FromIntPtr(context).Target!;
        try
        {
            if (!service.AcceptsEvents) return;
            if (!service.trays.TryGetValue(identifier, out var tray)) return;
            var generation = tray.Interaction.Generation;
            if (pointer == null) throw new InvalidDataException("The native status pointer event is missing.");
            var captured = MacTrayEvents.Copy(*pointer);
            service.dispatcher.Post(() =>
            {
                if (service.AcceptsEvents) service.DeliverTrayPointer(tray, captured, generation);
            });
        }
        catch (InvalidOperationException) when (!service.AcceptsEvents) { }
        catch (Exception error) { service.callbackError = error; }
    }

    public void Dispose()
    {
        if (disposed) return;
        VerifyThread();
        if (operations.Values.Any(operation => operation.Dialog != 0))
            throw new InvalidOperationException("Use DisposeAsync to cancel and await active native dialogs.");
        FinishDispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposing = true;
        lock (nativeGate)
        {
            if (sink != 0) MacMenuDriver.Check(MacServiceNative.CancelStatusMenus(sink), "AppKit status menu cancellation scheduling");
        }
        Task[] pending = [];
        await InvokeCleanupAsync(() =>
        {
            if (disposed) return;
            disposing = true;
            var dialogs = operations.Values.Where(operation => operation.Dialog != 0).ToArray();
            foreach (var operation in dialogs)
            {
                operation.DisposalRequested = true;
                MacServiceNative.DialogCancel(operation.Dialog);
            }
            pending = dialogs.Select(operation => operation.Finished.Task).ToArray();
        }).ConfigureAwait(false);
        await Task.WhenAll(pending).ConfigureAwait(false);
        await InvokeCleanupAsync(FinishDispose).ConfigureAwait(false);
    }

    private void FinishDispose()
    {
        if (disposed) return;
        VerifyThread();
        disposing = true;
        var errors = new List<Exception>();
        foreach (var tray in trays.Values.ToArray())
            try { RemoveTray(tray); } catch (Exception error) { errors.Add(error); }
        foreach (var shortcut in hotkeys.Values.ToArray())
            try { Unregister(shortcut); } catch (Exception error) { errors.Add(error); }
        try { Menus.Dispose(); } catch (Exception error) { errors.Add(error); }
        foreach (var operation in operations.Values.ToArray())
            CompleteFailure(operation, new ObjectDisposedException(nameof(MacDesktopServices)));
        lock (nativeGate) { MacServiceNative.Release(sink); sink = 0; }
        root.Free(); disposed = true;
        if (errors.Count != 0) throw new AggregateException("AppKit service cleanup failed.", errors);
    }

    private Task InvokeCleanupAsync(Action cleanup)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Run()
        {
            try { cleanup(); completion.TrySetResult(); }
            catch (Exception error) { completion.TrySetException(error); }
        }
        try { dispatcher.PostSystem(Run); }
        catch (InvalidOperationException) { QueueEmergencyCleanup(Run); }
        return completion.Task;
    }

    private void QueueEmergencyCleanup(Action cleanup)
    {
        lock (nativeGate)
        {
            if (sink == 0) throw new ObjectDisposedException(nameof(MacDesktopServices));
            emergencyCleanup.Enqueue(cleanup);
            // This only queues a main-thread callback and retains the native sink;
            // it invokes no AppKit or managed callback while nativeGate is held.
            MacServiceNative.Wake(sink);
        }
    }

    private void DrainEmergencyCleanup()
    {
        while (emergencyCleanup.TryDequeue(out var cleanup)) cleanup();
    }
}

public sealed class MacShortcutRegistration : IDesktopShortcutRegistration
{
    private readonly MacDesktopServices owner;
    internal MacShortcutRegistration(MacDesktopServices owner, long identifier, nint native, Shortcut shortcut)
        => (this.owner, Identifier, Native, Shortcut) = (owner, identifier, native, shortcut);
    internal long Identifier { get; }
    internal nint Native { get; }
    internal bool Disposed { get; set; }
    public Shortcut Shortcut { get; }
    public event Action? Activated;
    public event Action? Released;
    internal void Raise(int detail) { if (!Disposed) { if (detail == 1) Released?.Invoke(); else Activated?.Invoke(); } }
    public void Dispose() { if (!Disposed) owner.Unregister(this); }
}

public sealed class MacTrayIcon : IInteractiveDesktopTrayIcon
{
    private readonly MacDesktopServices owner;
    internal MacTrayIcon(MacDesktopServices owner, long identifier, nint native, string tooltip, MenuRoot? menu, string title, TrayMenuPolicy menuPolicy)
        => (this.owner, Identifier, Native, Tooltip, Menu, Title, MenuPolicy) = (owner, identifier, native, tooltip, menu, title, menuPolicy);
    internal long Identifier { get; }
    internal nint Native { get; }
    internal MacTrayInteraction Interaction { get; } = new();
    internal bool Disposed => Interaction.Disposed;
    internal bool Visible => Interaction.Visible;
    internal string Tooltip { get; set; }
    internal string Title { get; set; }
    internal MenuRoot? Menu { get; set; }
    internal IDisposable? MenuReference;
    internal TrayMenuPolicy MenuPolicy { get; set; }
    public TrayInteractionCapabilities InteractionCapabilities { get; } = new(true, true, true, true, true);
    public event Action<TrayActivation>? Activated;
    public event Action<TrayPointerEvent>? PointerEvent;
    internal void Raise(TrayActivation activation) => Activated?.Invoke(activation);
    internal void RaisePointer(TrayPointerEvent pointer) => PointerEvent?.Invoke(pointer);
    public void SetMenuPolicy(TrayMenuPolicy policy) => owner.SetTrayMenuPolicy(this, policy);
    public void Update(string tooltip, MenuRoot? menu = null) => owner.UpdateTray(this, tooltip, menu, Visible);
    public void SetVisible(bool visible) => owner.UpdateTray(this, Tooltip, Menu, visible);
    public void SetIcon(PixelBuffer pixels) => owner.SetTrayImage(this, pixels);
    public void SetIconFile(string? path) => owner.SetTrayImage(this, path is null ? null : owner.DecodeImage(File.ReadAllBytes(path)));
    public TrayRectangle? GetRectangle() => owner.GetTrayRectangle(this);
    public void Dispose() { if (!Disposed) owner.RemoveTray(this); }
}
