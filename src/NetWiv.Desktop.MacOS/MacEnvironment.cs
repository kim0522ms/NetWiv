using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.MacOS;

public sealed partial class MacOSDesktopBackend : IDesktopEnvironmentHost
{
    private readonly List<Action<DesktopBackendContext>> startupEvents = [];
    private bool activationHandoffReady;
    internal int ReceivedOpenUrlCount { get; private set; }
    public DesktopCapabilities Capabilities => DesktopCapabilities.Monitors | DesktopCapabilities.ApplicationVisibility |
        DesktopCapabilities.CurrentMonitor | DesktopCapabilities.MonitorFromPoint;
    public ValueTask<IReadOnlyList<DesktopMonitor>> GetMonitorsAsync() => Dispatcher.InvokeAsync(CaptureMonitorsOnUi);
    private IReadOnlyList<DesktopMonitor> CaptureMonitorsOnUi()
    {
        var monitors = new List<DesktopMonitor>();
        var count = AppleNative.MonitorCount();
        for (var index = 0; index < count; index++)
        {
            if (AppleNative.MonitorGet(index, out var monitor) == 0) throw new InvalidOperationException("The AppKit monitor list changed during enumeration.");
            monitors.Add(new DesktopMonitor(monitor.Identifier.ToString(CultureInfo.InvariantCulture),
                new PhysicalPoint(Round(monitor.X), Round(monitor.Y)), new PhysicalSize(Round(monitor.Width), Round(monitor.Height)),
                new PhysicalPoint(Round(monitor.WorkX), Round(monitor.WorkY)), new PhysicalSize(Round(monitor.WorkWidth), Round(monitor.WorkHeight)),
                monitor.Scale, monitor.Primary != 0));
        }
        return monitors.AsReadOnly();
    }
    public ValueTask<DesktopMonitor?> GetCurrentMonitorAsync(IWindowHost window) => Dispatcher.InvokeAsync<DesktopMonitor?>(() =>
    {
        if (window is not MacOSWindowHost native) throw new ArgumentException("A current-monitor query requires a macOS window.", nameof(window));
        var identifier = native.MonitorIdOnUi(this);
        return identifier == 0 ? null : CaptureMonitorsOnUi().FirstOrDefault(monitor => monitor.Id == identifier.ToString(CultureInfo.InvariantCulture));
    });
    public ValueTask<DesktopMonitor?> GetMonitorFromPointAsync(PhysicalPoint point) => Dispatcher.InvokeAsync<DesktopMonitor?>(() =>
        CaptureMonitorsOnUi().FirstOrDefault(monitor => point.X >= monitor.Position.X && point.Y >= monitor.Position.Y &&
            (long)point.X < (long)monitor.Position.X + monitor.Size.Width && (long)point.Y < (long)monitor.Position.Y + monitor.Size.Height));
    public ValueTask HideApplicationAsync() => SetApplicationVisibleAsync(false);
    public ValueTask ShowApplicationAsync() => SetApplicationVisibleAsync(true);
    private ValueTask SetApplicationVisibleAsync(bool visible) => new(Dispatcher.InvokeAsync(() =>
    {
        if (AppleNative.ApplicationVisible(visible ? 1 : 0) == 0) throw new InvalidOperationException("AppKit application visibility failed.");
        return true;
    }).AsTask());
    private static int Round(double value) => checked((int)Math.Round(value, MidpointRounding.AwayFromZero));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativeApplicationEvent(nint context, int kind, nuint count, nint urls)
    {
        using var scope = UiExecutionContext.Suppress();
        var backend = (MacOSDesktopBackend)GCHandle.FromIntPtr(context).Target!;
        try
        {
            if (kind == 3) { backend.RequestStop(); return; }
            if (backend.IsStopping) return;
            if (kind == 4) throw new InvalidDataException("AppKit rejected an activation URL batch before delivery.");
            if (!backend.activationHandoffReady && backend.startupEvents.Count >= 32)
                throw new InvalidOperationException("The AppKit startup activation queue is full.");
            Action<DesktopBackendContext> forward;
            if (kind == 1) forward = target => target.Reopened();
            else if (kind == 2)
            {
                var captured = MacActivationUrls.Copy(count, urls);
                backend.ReceivedOpenUrlCount += captured.Length;
                forward = target => target.OpenedUrls(captured);
            }
            else throw new InvalidDataException("AppKit returned an unknown application event.");
            if (!backend.activationHandoffReady) backend.startupEvents.Add(forward);
            else forward(backend._context!);
        }
        catch (Exception error) { backend.CallbackFailed(error); }
    }
}

internal sealed partial class MacOSWindowHost : IWebViewBrowsingDataHost
{
    internal uint MonitorIdOnUi(MacOSDesktopBackend owner)
    {
        EnsureOpen();
        if (!ReferenceEquals(_backend, owner)) throw new ArgumentException("The window belongs to another desktop session.", nameof(owner));
        return AppleNative.WindowMonitor(_native);
    }
    private readonly Dictionary<ulong, TaskCompletionSource> dataClears = [];
    private ulong nextDataClear;
    public BrowsingDataKinds SupportedDataKinds => BrowsingDataKinds.All;
    public async ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds)
    {
        if ((kinds & ~BrowsingDataKinds.All) != 0) throw new ArgumentOutOfRangeException(nameof(kinds));
        if (kinds == BrowsingDataKinds.None) return;
        var completion = await _backend.Dispatcher.InvokeAsync(() =>
        {
            EnsureOpen();
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var identifier = ++nextDataClear;
            dataClears.Add(identifier, pending);
            if (AppleNative.WebViewClearData(_native, (int)kinds, identifier) == 0)
            {
                dataClears.Remove(identifier); pending.TrySetException(new InvalidOperationException("WK website-data removal failed."));
            }
            return pending.Task;
        }).ConfigureAwait(false);
        await completion.ConfigureAwait(false);
    }
    private void CompleteDataClear(ulong identifier)
    {
        if (dataClears.Remove(identifier, out var pending)) pending.TrySetResult();
    }
}
