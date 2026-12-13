namespace NetWiv.Desktop.Services;

/// <summary>GTK3 services on the same UI dispatcher as the Linux desktop backend.</summary>
public sealed partial class LinuxDesktopServices : IDesktopServices
{
    private readonly IUiDispatcher dispatcher;
    private readonly LinuxMenuDriver menuDriver;
    private readonly List<IDesktopTrayIcon> trays = [];
    private volatile bool disposed;
    private readonly object disposalGate = new();
    private Task? disposalCompletion;
    private nint htmlOwner;
    private readonly HashSet<LinuxDialog> dialogs = [];
    public LinuxDesktopServices(IUiDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("GTK services require Linux.");
        this.dispatcher = dispatcher;
        VerifyAccess();
        if (LinuxNative.gdk_display_get_default() == 0) throw new InvalidOperationException("Initialize the GTK desktop backend first.");
        menuDriver = new LinuxMenuDriver(dispatcher, ShowMenuAbout, DisplayBackend == "GdkX11Display");
        Menus = new DesktopMenus(dispatcher, menuDriver);
        menuDriver.ActionFailed = Menus.ReportActionFailure;
    }
    public DesktopMenus Menus { get; }
    public DesktopServiceCapabilities SupportedCapabilities
    {
        get
        {
            var shortcutsAvailable = DisplayBackend == "GdkX11Display" ? LinuxXcbShortcuts.Available : LinuxPortalShortcuts.Available;
            return new(true, true, LinuxTrayIcon.Available && LinuxBus.HasName("org.kde.StatusNotifierWatcher"), shortcutsAvailable,
                shortcutsAvailable, true, true, true, true, ClipboardImage: true, Notifications: LinuxBus.HasName("org.freedesktop.Notifications"), ImageDecoding: true, Paths: true, ClipboardClear: true);
        }
    }
    public string DisplayBackend => LinuxNative.Utf8(LinuxNative.g_type_name_from_instance(LinuxNative.gdk_display_get_default()));
    private void VerifyAccess()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("GTK services must run on the owning UI dispatcher.");
    }
    public void Dispose()
    {
        if (disposed) return;
        VerifyAccess();
        foreach (var dialog in dialogs.ToArray()) dialog.Cancel();
        foreach (var tray in trays.ToArray()) tray.Dispose();
        ReleaseLauncher();
        shortcuts?.Dispose();
        foreach (var portal in portalShortcuts.ToArray()) portal.Dispose();
        CancelClipboardReads();
        if (htmlOwner != 0) LinuxNative.gtk_clipboard_clear(Clipboard);
        Menus.Dispose();
        disposed = true;
    }
    public ValueTask DisposeAsync()
    {
        lock (disposalGate) return new(disposalCompletion ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        var pending = await dispatcher.InvokeSystemAsync(() =>
        {
            var pending = portalShortcuts.Select(portal => portal.Completion).ToArray();
            Dispose(); return pending;
        }).ConfigureAwait(false);
        await Task.WhenAll(pending).ConfigureAwait(false);
    }
}
