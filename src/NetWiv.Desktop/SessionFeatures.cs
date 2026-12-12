namespace NetWiv.Desktop;

public sealed partial class DesktopSession
{
    private readonly IReadOnlyList<IDesktopLifecycle> lifecycleParticipants;
    private readonly List<IDesktopLifecycle> startedLifecycles = [];
    private readonly CancellationTokenSource sessionLifetime = new();
    private Task? lifecycleStartup;
    private Task? preparingStop;
    private int lifetimeCancelled;
    private static readonly AsyncLocal<LifecycleCall?> LifecycleCallback = new();
    public CancellationToken StoppingToken => sessionLifetime.Token;
    public event Action<string, string>? DocumentInvalidated;
    public IReadOnlyList<DesktopWindow> Windows { get { lock (gate) return windows.Values.ToArray(); } }
    public bool TryGetWindow(string id, out DesktopWindow window)
    {
        lock (gate) return windows.TryGetValue(id, out window!);
    }
    public DesktopWindow GetWindow(string id) => TryGetWindow(id, out var window) ? window
        : throw new KeyNotFoundException("The window does not exist.");

    public bool IsDocumentCurrent(EndpointContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.DocumentLifetime.IsCancellationRequested) return false;
        lock (gate)
        {
            if (childViews.TryGetValue(context.WebViewId, out var child))
                return child.Parent.Id == context.WindowId && child.IsDocumentCurrent(context.DocumentEpoch);
            return windows.TryGetValue(context.WindowId, out var window) && window.WebViewId == context.WebViewId
                && window.IsDocumentCurrent(context.DocumentEpoch);
        }
    }

    internal void NotifyDocumentInvalidated(string webViewId, string epoch)
    {
        try { Dispatcher.PostSystem(() => DocumentInvalidated?.Invoke(webViewId, epoch)); }
        catch (InvalidOperationException error) { if (State == DesktopSessionState.Running) Fail(error); }
    }

    /// <summary>Runs one guest-authorized operation. Nested queued work and awaited continuations
    /// retain this exact document lease and recheck it at every UI execution turn.</summary>
    public async ValueTask<T> InvokeForDocumentAsync<T>(EndpointContext context,
        Func<DesktopWindow, ValueTask<T>> operation, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(operation);
        var window = GetWindow(context.WindowId);
        await GetWebView(context.WebViewId).WaitForHostAsync().ConfigureAwait(false);
        var lease = new UiExecutionLease(() => IsDocumentCurrent(context), context.DocumentLifetime);
        using var scope = UiExecutionContext.Enter(lease);
        var pending = await Dispatcher.InvokeAsync(() => operation(window), beforeAdmission).ConfigureAwait(false);
        return await pending.ConfigureAwait(false);
    }
    public async ValueTask InvokeForDocumentAsync(EndpointContext context,
        Func<DesktopWindow, ValueTask> operation, CancellationToken beforeAdmission = default)
    {
        await InvokeForDocumentAsync(context, async window =>
        {
            await operation(window).ConfigureAwait(false);
            return true;
        }, beforeAdmission).ConfigureAwait(false);
    }

    internal Task StartLifecyclesAsync()
    {
        lock (gate) return lifecycleStartup ??= StartLifecyclesCoreAsync();
    }
    internal Task PrepareStopAsync()
    {
        lock (gate) return preparingStop ??= PrepareStopCoreAsync();
    }
    private async Task PrepareStopCoreAsync()
    {
        using var scope = UiExecutionContext.System();
        await Task.Yield();
        BeginStopping();
        await StopLifecyclesAsync().ConfigureAwait(false);
    }
    private async Task StartLifecyclesCoreAsync()
    {
        await Task.Yield();
        foreach (var lifecycle in lifecycleParticipants)
        {
            lock (gate)
            {
                if (state != DesktopSessionState.Running) return;
                startedLifecycles.Add(lifecycle);
            }
            var prior = LifecycleCallback.Value;
            var call = new LifecycleCall(this);
            LifecycleCallback.Value = call;
            try { await lifecycle.StartAsync(this, StoppingToken).ConfigureAwait(false); }
            finally { call.Active = false; LifecycleCallback.Value = prior; }
        }
    }
    private async Task StopLifecyclesAsync()
    {
        Task? startup;
        lock (gate) startup = lifecycleStartup;
        if (startup is not null)
        {
            try { await startup.ConfigureAwait(false); }
            catch (OperationCanceledException) when (StoppingToken.IsCancellationRequested) { }
            catch (Exception error) { RecordFailure(error); }
        }
        IDesktopLifecycle[] snapshot;
        lock (gate) { snapshot = startedLifecycles.ToArray(); startedLifecycles.Clear(); }
        foreach (var lifecycle in snapshot.Reverse())
        {
            var prior = LifecycleCallback.Value;
            var call = new LifecycleCall(this);
            LifecycleCallback.Value = call;
            try { await lifecycle.StopAsync(this, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { RecordFailure(error); }
            finally { call.Active = false; LifecycleCallback.Value = prior; }
        }
    }
    private void CancelSessionLifetime()
    {
        if (Interlocked.Exchange(ref lifetimeCancelled, 1) == 0) _ = ObserveSessionCancellationAsync();
    }
    private async Task ObserveSessionCancellationAsync()
    {
        try { await sessionLifetime.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { RecordFailure(error); }
    }
    private sealed class LifecycleCall(DesktopSession session)
    {
        public DesktopSession Session { get; } = session;
        public volatile bool Active = true;
    }
}
