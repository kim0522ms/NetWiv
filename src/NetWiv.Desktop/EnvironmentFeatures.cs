namespace NetWiv.Desktop;

[Flags]
public enum DesktopCapabilities { None = 0, Monitors = 1, ApplicationVisibility = 2, CurrentMonitor = 4, MonitorFromPoint = 8 }
public sealed record DesktopMonitor(string Id, PhysicalPoint Position, PhysicalSize Size,
    PhysicalPoint WorkAreaPosition, PhysicalSize WorkAreaSize, double ScaleFactor, bool Primary);

public interface IDesktopEnvironmentHost
{
    DesktopCapabilities Capabilities { get; }
    ValueTask<IReadOnlyList<DesktopMonitor>> GetMonitorsAsync();
    /// <summary>Uses the live native window's monitor association, including compositors without global window coordinates.</summary>
    ValueTask<DesktopMonitor?> GetCurrentMonitorAsync(IWindowHost window) =>
        throw new NotSupportedException("The backend does not support querying a window's monitor.");
    /// <summary>Returns the display containing a physical desktop point, or null outside every display.</summary>
    ValueTask<DesktopMonitor?> GetMonitorFromPointAsync(PhysicalPoint point) =>
        throw new NotSupportedException("The backend does not support querying a monitor by point.");
    ValueTask HideApplicationAsync();
    ValueTask ShowApplicationAsync();
}

[Flags]
public enum BrowsingDataKinds { None = 0, Cookies = 1, Cache = 2, LocalStorage = 4, IndexedDb = 8, All = 15 }

/// <summary>Clears data in this WebView's browser context. Shared-context views observe the deletion too.</summary>
public interface IWebViewBrowsingDataHost
{
    BrowsingDataKinds SupportedDataKinds { get; }
    ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds);
}

public sealed record DesktopRestartPlan(string ExecutablePath, IReadOnlyList<string> Arguments);
/// <summary>Provided explicitly by the host. Called after the native loop has stopped, never during tests implicitly.</summary>
public interface IDesktopRestartHandler { void Restart(DesktopRestartPlan plan); }

public sealed partial class DesktopSession
{
    public event Action? Reopened;
    public event Action<IReadOnlyList<Uri>>? OpenedUrls;
    internal DesktopRestartPlan? RestartPlan { get; private set; }
    public bool CanRestart { get; internal set; }
    public async ValueTask<DesktopCapabilities> GetCapabilitiesAsync(CancellationToken token = default) =>
        await Dispatcher.InvokeAsync(() => (backend as IDesktopEnvironmentHost)?.Capabilities ?? DesktopCapabilities.None, token).ConfigureAwait(false);
    public async ValueTask<IReadOnlyList<DesktopMonitor>> GetMonitorsAsync(CancellationToken token = default)
    {
        var pending = await Dispatcher.InvokeAsync(() => EnvironmentHost(DesktopCapabilities.Monitors).GetMonitorsAsync(), token).ConfigureAwait(false);
        return (await pending.ConfigureAwait(false)).ToArray();
    }
    public async ValueTask<DesktopMonitor?> GetCurrentMonitorAsync(DesktopWindow window, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!ReferenceEquals(window.Session, this)) throw new ArgumentException("The window must belong to this desktop session.", nameof(window));
        beforeAdmission.ThrowIfCancellationRequested();
        var nativeWindow = await window.HostReady.WaitAsync(beforeAdmission).ConfigureAwait(false);
        var pending = await Dispatcher.InvokeAsync(() =>
        {
            lock (gate)
            {
                if (window.IsClosed || !windows.TryGetValue(window.Id, out var current) || !ReferenceEquals(current, window))
                    throw new ObjectDisposedException(nameof(window));
            }
            return EnvironmentHost(DesktopCapabilities.CurrentMonitor).GetCurrentMonitorAsync(nativeWindow);
        }, beforeAdmission).ConfigureAwait(false);
        return await pending.ConfigureAwait(false);
    }
    public async ValueTask<DesktopMonitor?> GetMonitorFromPointAsync(PhysicalPoint point, CancellationToken beforeAdmission = default)
    {
        var pending = await Dispatcher.InvokeAsync(() => EnvironmentHost(DesktopCapabilities.MonitorFromPoint)
            .GetMonitorFromPointAsync(point), beforeAdmission).ConfigureAwait(false);
        return await pending.ConfigureAwait(false);
    }
    public ValueTask HideAsync(CancellationToken token = default) => ApplicationVisibility(false, token);
    public ValueTask ShowAsync(CancellationToken token = default) => ApplicationVisibility(true, token);
    private async ValueTask ApplicationVisibility(bool visible, CancellationToken token)
    {
        var pending = await Dispatcher.InvokeAsync(() => visible
            ? EnvironmentHost(DesktopCapabilities.ApplicationVisibility).ShowApplicationAsync()
            : EnvironmentHost(DesktopCapabilities.ApplicationVisibility).HideApplicationAsync(), token).ConfigureAwait(false);
        await pending.ConfigureAwait(false);
    }
    private IDesktopEnvironmentHost EnvironmentHost(DesktopCapabilities capability)
    {
        if (State != DesktopSessionState.Running) throw new InvalidOperationException("The desktop session is not running.");
        return backend is IDesktopEnvironmentHost host && (host.Capabilities & capability) == capability ? host
            : throw new NotSupportedException("The desktop backend does not support this operation.");
    }
    public async ValueTask RequestRestartAsync(DesktopRestartPlan plan, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!CanRestart) throw new NotSupportedException("Configure an explicit desktop restart handler first.");
        if (!Path.IsPathFullyQualified(plan.ExecutablePath)) throw new ArgumentException("Restart requires an absolute executable path.", nameof(plan));
        var snapshot = plan with { Arguments = plan.Arguments.ToArray() };
        await Dispatcher.InvokeAsync(() =>
        {
            if (State != DesktopSessionState.Running) throw new InvalidOperationException("The desktop session is not running.");
            RestartPlan = snapshot;
            BeginStopping();
            return true;
        }, beforeAdmission).ConfigureAwait(false);
        using var scope = UiExecutionContext.Suppress();
        await StopAsync().ConfigureAwait(false);
    }
}
