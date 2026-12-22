using System.Threading.Channels;

namespace NetWiv.Desktop;

/// <summary>Collects endpoint, permission and lifecycle registrations for a single application.</summary>
public sealed class DesktopApplicationBuilder
{
    private readonly IDesktopBackend backend;
    private bool built;
    internal DesktopApplicationBuilder(IDesktopBackend backend) => this.backend = backend;
    /// <summary>Register handlers here before calling Build. Registration alone grants no caller access.</summary>
    public EndpointRegistry Endpoints { get; } = new();
    /// <summary>Lists the callers that can invoke each endpoint. A matching denial takes precedence.</summary>
    public EndpointPermissions Permissions { get; } = new();
    /// <summary>Defaults to true. Set to false for a resident application with a separate exit action.</summary>
    public bool ExitOnLastWindowClose { get; set; } = true;
    /// <summary>Register each participant once. Build snapshots this list.</summary>
    public IList<IDesktopLifecycle> Lifecycles { get; } = new List<IDesktopLifecycle>();
    /// <summary>Handles an approved restart plan after the native event loop stops.</summary>
    public IDesktopRestartHandler? RestartHandler { get; set; }
    /// <summary>Optional signed update feed, checked on the configured schedule.</summary>
    public DesktopUpdater? Updater { get; set; }

    /// <summary>Freezes the endpoint and permission registries and consumes the builder.</summary>
    /// <returns>The application that owns the selected desktop backend.</returns>
    /// <exception cref="InvalidOperationException">The builder was consumed or the lifecycle list contains a null or duplicate participant.</exception>
    public DesktopApplication Build()
    {
        if (built) throw new InvalidOperationException("The builder has already been used.");
        built = true;
        var lifecycleSnapshot = Lifecycles.ToArray();
        if (lifecycleSnapshot.Any(lifecycle => lifecycle is null)
            || lifecycleSnapshot.Distinct(ReferenceEqualityComparer.Instance).Count() != lifecycleSnapshot.Length)
            throw new InvalidOperationException("Lifecycle participants must be non-null and registered exactly once.");
        Endpoints.Freeze();
        Permissions.Freeze();
        return new DesktopApplication(backend, Endpoints, Permissions, ExitOnLastWindowClose, lifecycleSnapshot, RestartHandler)
            { Updater = Updater };
    }
}

/// <summary>Owns the native backend and runs one desktop session on the calling main thread.</summary>
public sealed class DesktopApplication : IDisposable
{
    internal DesktopUpdater? Updater { get; init; }
    private readonly IDesktopBackend backend;
    private readonly EndpointRegistry endpoints;
    private readonly EndpointPermissions permissions;
    private readonly bool exitOnLastWindowClose;
    private readonly IReadOnlyList<IDesktopLifecycle> lifecycles;
    private readonly IDesktopRestartHandler? restartHandler;
    private DesktopSession? session;
    private bool disposed;

    internal DesktopApplication(IDesktopBackend backend, EndpointRegistry endpoints, EndpointPermissions permissions,
        bool exitOnLastWindowClose, IReadOnlyList<IDesktopLifecycle> lifecycles, IDesktopRestartHandler? restartHandler)
        => (this.backend, this.endpoints, this.permissions, this.exitOnLastWindowClose, this.lifecycles, this.restartHandler)
            = (backend, endpoints, permissions, exitOnLastWindowClose, lifecycles, restartHandler);

    /// <summary>Begins configuration without starting the event loop.</summary>
    /// <param name="backend">The platform implementation for the current operating system.</param>
    /// <exception cref="ArgumentNullException">The backend is null.</exception>
    public static DesktopApplicationBuilder CreateBuilder(IDesktopBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        return new(backend);
    }

    /// <summary>Runs the native event loop on the calling main thread. Startup is asynchronous after the pump is ready.</summary>
    /// <param name="startup">Creates initial windows and starts application work after the UI pump becomes available.</param>
    /// <exception cref="ObjectDisposedException">The application has already been disposed.</exception>
    /// <exception cref="ArgumentNullException">The startup callback is null.</exception>
    /// <exception cref="InvalidOperationException">Run was called twice or the session failed. Inspect the inner exception for a session failure.</exception>
    public void Run(Func<DesktopSession, ValueTask> startup)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(startup);
        if (session is not null) throw new InvalidOperationException("An application can run only once.");
        session = new DesktopSession(backend, endpoints, permissions, exitOnLastWindowClose, lifecycles);
        session.CanRestart = restartHandler is not null;
        var context = new DesktopBackendContext(session, startup);
        session.Updater = Updater;
        using var updates = CancellationTokenSource.CreateLinkedTokenSource(session.StoppingToken);
        var polling = Updater?.CheckInterval is { } interval
            ? Task.Run(() => Updater.RunAsync(interval, updates.Token)) : Task.CompletedTask;
        try { backend.Run(context); }
        finally
        {
            context.Stopped();
            context.ObserveStartup();
            updates.Cancel();
            polling.GetAwaiter().GetResult();
        }
        if (session.Failure is { } error) throw new InvalidOperationException("The desktop session failed.", error);
        if (session.RestartPlan is { } plan) restartHandler!.Restart(plan);
        else Updater?.InstallOnExit();
    }

    /// <summary>Releases the backend after the event loop stops. Repeated calls have no effect.</summary>
    /// <exception cref="InvalidOperationException">The session is still active.</exception>
    public void Dispose()
    {
        if (disposed) return;
        if (session is { State: not DesktopSessionState.Stopped })
            throw new InvalidOperationException("Stop the desktop event loop before disposing the application.");
        disposed = true;
        (backend as IDisposable)?.Dispose();
    }
}

/// <summary>Backend startup/teardown callbacks run on the owning event-loop thread.
/// Native activation ingress is bounded and may queue before Start.</summary>
public sealed class DesktopBackendContext
{
    private readonly DesktopSession session;
    private Func<DesktopSession, ValueTask>? startup;
    private readonly Channel<IReadOnlyList<Uri>> activations = Channel.CreateBounded<IReadOnlyList<Uri>>(new BoundedChannelOptions(32)
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
        FullMode = BoundedChannelFullMode.Wait
    });
    private Task? activationConsumer;
    internal Task ActivationCompletion => activationConsumer ?? Task.CompletedTask;
    private bool started;
    internal DesktopBackendContext(DesktopSession session, Func<DesktopSession, ValueTask> startup)
        => (this.session, this.startup) = (session, startup);

    public void Start(QueuedUiDispatcher dispatcher, Uri localAssetBase)
    {
        if (started) throw new InvalidOperationException("The backend has already started.");
        if (session.State != DesktopSessionState.Created) throw new InvalidOperationException("The desktop session stopped before backend startup.");
        if (!dispatcher.CheckAccess()) throw new InvalidOperationException("Start must run on the UI thread.");
        if (!localAssetBase.IsAbsoluteUri || string.IsNullOrEmpty(localAssetBase.Host) || localAssetBase.UserInfo.Length != 0)
            throw new ArgumentException("A local asset origin is required.", nameof(localAssetBase));
        started = true;
        session.Start(dispatcher, localAssetBase);
        dispatcher.Faulted += session.Fail;
        activationConsumer = ConsumeActivationsAsync();
        dispatcher.PostSystem(() => starting = StartAsync());
    }

    /// <summary>A startup callback that stops the session resumes while the native loop ends. Its later
    /// failure belongs to this run. Any other stop leaves an unfinished callback behind, as before.</summary>
    internal void ObserveStartup()
    {
        if (session.StoppedByStartup && Volatile.Read(ref starting) is { } pending) pending.Wait(TimeSpan.FromSeconds(30));
    }

    private Task? starting;
    private async Task StartAsync()
    {
        try
        {
            await session.StartLifecyclesAsync().ConfigureAwait(false);
            session.EnterStartup();
            // Backends keep this context for the full native loop. Transfer the
            // single-use callback before awaiting it so its captures can be collected.
            if (session.State == DesktopSessionState.Running)
                await (Interlocked.Exchange(ref startup, null)?.Invoke(session) ?? ValueTask.CompletedTask).ConfigureAwait(false);
            if (session.State == DesktopSessionState.Running) session.Updater?.ConfirmStartup();
            session.CompleteStartup();
        }
        catch (Exception error) { session.Fail(error); }
    }

    public void Stopping() { session.BeginStopping(); activations.Writer.TryComplete(); }
    public bool IsStopping => session.State is DesktopSessionState.Stopping or DesktopSessionState.Stopped;
    /// <summary>Await while the native pump is alive, before destroying native owners.</summary>
    public async ValueTask PrepareStopAsync()
    {
        await session.PrepareStopAsync().ConfigureAwait(false);
        if (activationConsumer is { } consumer) await consumer.ConfigureAwait(false);
    }
    public void Stopped()
    {
        session.End();
        Interlocked.Exchange(ref startup, null);
        activations.Writer.TryComplete();
        if (activationConsumer is null) while (activations.Reader.TryRead(out _)) { }
    }
    public void Fail(Exception error) => session.Fail(error);
    /// <summary>Queues one native activation. At most 32 batches are buffered plus one being delivered;
    /// overflow and subscriber exceptions fail the session instead of silently losing an activation.</summary>
    public void Reopened() => QueueActivation(Array.Empty<Uri>());
    public void OpenedUrls(IReadOnlyList<Uri> urls) => QueueActivation(urls);

    private void QueueActivation(IReadOnlyList<Uri> urls)
    {
        UiExecutionContext.RequireHostContext();
        if (IsStopping) return;
        var snapshot = DesktopSession.SnapshotActivationUrls(urls);
        if (!activations.Writer.TryWrite(snapshot) && !IsStopping)
            session.Fail(new InvalidOperationException("The native activation queue is full."));
    }
    private async Task ConsumeActivationsAsync()
    {
        using var scope = UiExecutionContext.Suppress();
        try
        {
            await session.WaitForStartupAsync(session.StoppingToken).ConfigureAwait(false);
            await foreach (var activation in activations.Reader.ReadAllAsync(session.StoppingToken).ConfigureAwait(false))
                await session.DispatchActivationAsync(activation, session.StoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsStopping) { }
        catch (Exception error) { session.Fail(error); }
        finally
        {
            activations.Writer.TryComplete();
            while (activations.Reader.TryRead(out _)) { }
        }
    }
}

/// <summary>Coordinates live windows, document access and shutdown for one run of the application.</summary>
public sealed partial class DesktopSession
{
    internal DesktopUpdater? Updater { get; set; }
    private readonly object gate = new();
    private readonly IDesktopBackend backend;
    private readonly EndpointRegistry endpoints;
    private readonly EndpointPermissions permissions;
    private readonly bool exitOnLastWindowClose;
    private readonly Dictionary<string, DesktopWindow> windows = new(StringComparer.Ordinal);
    private QueuedUiDispatcher? dispatcher;
    private Uri? localBase;
    private DesktopSessionState state = DesktopSessionState.Created;
    private Task? stopping;
    private Exception? failure;
    internal DesktopSession(IDesktopBackend backend, EndpointRegistry endpoints, EndpointPermissions permissions,
        bool exitOnLastWindowClose = true, IReadOnlyList<IDesktopLifecycle>? lifecycles = null)
    {
        (this.backend, this.endpoints, this.permissions, this.exitOnLastWindowClose) = (backend, endpoints, permissions, exitOnLastWindowClose);
        endpointDispatcher = new EndpointDispatcher(endpoints, permissions, StoppingToken);
        this.lifecycleParticipants = lifecycles ?? [];
    }
    /// <summary>Current lifecycle state. A running session can admit new windows.</summary>
    public DesktopSessionState State { get { lock (gate) return state; } }
    /// <summary>The recorded session error, or null when no failure has been recorded.</summary>
    public Exception? Failure { get { lock (gate) return failure; } }
    /// <summary>Schedules work on the owning event-loop thread once startup has begun.</summary>
    public IUiDispatcher Dispatcher => dispatcher ?? throw new InvalidOperationException("The session has not started.");
    /// <summary>Base URI assigned by the backend for local resources. Available after session startup.</summary>
    public Uri LocalAssetBase => localBase ?? throw new InvalidOperationException("The session has not started.");

    internal void Start(QueuedUiDispatcher ui, Uri assetBase)
    {
        lock (gate)
        {
            if (state != DesktopSessionState.Created) throw new InvalidOperationException("The desktop session has already started or stopped.");
            state = DesktopSessionState.Starting;
            dispatcher = ui;
            localBase = assetBase;
            state = DesktopSessionState.Running;
        }
    }

    /// <summary>Creates a top-level window and its primary WebView through the UI dispatcher.</summary>
    /// <param name="window">Provide a unique ID and positive dimensions.</param>
    /// <param name="webView">Primary view settings. Omitting these uses the default WebView options.</param>
    /// <param name="beforeAdmission">Cancels queued work before the dispatcher admits it.</param>
    /// <returns>The window attached to its native host.</returns>
    /// <exception cref="ArgumentException">The window ID is blank or already in use.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Dimensions, state, effect or close timeout are invalid.</exception>
    /// <exception cref="NotSupportedException">The backend cannot apply the requested focus policy.</exception>
    /// <exception cref="InvalidOperationException">The session is not running or stopped during creation.</exception>
    public async ValueTask<DesktopWindow> CreateWindowAsync(WindowOptions window, WebViewOptions? webView = null,
        CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.EnableCursorConfinement && !backend.SupportsCursorConfinement)
            throw new NotSupportedException("This backend does not support asynchronous cursor confinement.");
        if ((!window.InitiallyFocused || !window.Focusable) && !backend.SupportsWindowFocusPolicy)
            throw new NotSupportedException("The backend does not support initial activation or focusability policies.");
        ArgumentException.ThrowIfNullOrWhiteSpace(window.Id);
        if (window.Width <= 0 || window.Height <= 0) throw new ArgumentOutOfRangeException(nameof(window));
        if (!Enum.IsDefined(window.State) || !Enum.IsDefined(window.Effect)) throw new ArgumentOutOfRangeException(nameof(window));
        if (window.SizeConstraints is { } constraints) FeatureValidation.Constraints(constraints);
        if (window.CloseDeferralTimeout <= TimeSpan.Zero || window.CloseDeferralTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(window), "The close deferral timeout must be positive and supported by the timer.");
        var view = FeatureValidation.SnapshotWebView(webView ?? new());
        var owned = new DesktopWindow(this, window.Id, endpoints, permissions, window.CloseDeferralTimeout);
        lock (gate)
        {
            if (state != DesktopSessionState.Running) throw new InvalidOperationException("The desktop session is not running.");
            if (!windows.TryAdd(window.Id, owned)) throw new ArgumentException("The window ID is already in use.", nameof(window));
        }
        try
        {
            var creation = await Dispatcher.InvokeAsync(() => backend.CreateWindowAsync(window, view, owned.Callbacks), beforeAdmission).ConfigureAwait(false);
            var host = await creation.ConfigureAwait(false);
            owned.Attach(host);
            if (State != DesktopSessionState.Running)
            {
                await owned.CloseAsync().ConfigureAwait(false);
                throw new InvalidOperationException("The session stopped during window creation.");
            }
            owned.WebView.ObserveAssets(view);
            return owned;
        }
        catch (Exception error)
        {
            owned.CreationFailed(error);
            owned.Invalidate();
            lock (gate)
            {
                if (windows.TryGetValue(window.Id, out var current) && ReferenceEquals(current, owned)) windows.Remove(window.Id);
            }
            throw;
        }
    }

    private static readonly AsyncLocal<DesktopSession?> startupFlow = new();
    private volatile bool stoppedByStartup;
    internal bool StoppedByStartup => stoppedByStartup;
    internal void EnterStartup() => startupFlow.Value = this;

    public ValueTask StopAsync()
    {
        if (ReferenceEquals(startupFlow.Value, this)) stoppedByStartup = true;
        if (LifecycleCallback.Value is { Active: true } current && ReferenceEquals(current.Session, this))
            throw new InvalidOperationException("A lifecycle callback cannot await its own shutdown. Use RequestStop instead.");
        lock (gate)
        {
            if (state == DesktopSessionState.Stopped) return ValueTask.CompletedTask;
            if (stopping is null || (stopping.IsCompleted && state == DesktopSessionState.Running)) stopping = StopCoreAsync();
            return new ValueTask(stopping);
        }
    }
    public void RequestStop()
    {
        var prior = LifecycleCallback.Value;
        LifecycleCallback.Value = null;
        try { _ = StopAsync(); }
        finally { LifecycleCallback.Value = prior; }
    }

    private async Task StopCoreAsync()
    {
        // Yield before touching user/native code so StopAsync never invokes it under gate.
        await Task.Yield();
        if (UiExecutionContext.Current is not null)
        {
            try { await Dispatcher.InvokeAsync(() => { BeginStopping(); return true; }).ConfigureAwait(false); }
            catch (Exception) when (Failure is not null || State == DesktopSessionState.Stopping) { BeginStopping(); }
        }
        using var scope = UiExecutionContext.System();
        await PrepareStopAsync().ConfigureAwait(false);
        DesktopWindow[] snapshot;
        lock (gate) snapshot = windows.Values.ToArray();
        foreach (var window in snapshot)
        {
            try { await window.CloseAsync().ConfigureAwait(false); }
            catch (Exception error) { RecordFailure(error); }
        }
        try
        {
            if (dispatcher is not null)
                await dispatcher.InvokeAsync(() => { backend.RequestStop(); return true; }).ConfigureAwait(false);
            else backend.RequestStop();
        }
        catch (Exception error)
        {
            RecordFailure(error);
            try { backend.RequestStop(); }
            catch (Exception stopError) { RecordFailure(stopError); }
        }
    }

    internal void BeginStopping()
    {
        DesktopWindow[] snapshot;
        lock (gate)
        {
            if (state is DesktopSessionState.Stopping or DesktopSessionState.Stopped) return;
            state = DesktopSessionState.Stopping;
            snapshot = windows.Values.ToArray();
        }
        CancelSessionLifetime();
        CancelStartup();
        foreach (var window in snapshot) window.Invalidate();
        dispatcher?.CloseAdmission();
    }

    internal void End()
    {
        BeginStopping();
        try { endpointDispatcher.Dispose(); }
        catch (AggregateException error) { RecordFailure(error); }
        if (dispatcher is not null)
        {
            dispatcher.Faulted -= Fail;
            dispatcher.Stop();
        }
        Reopened = null;
        OpenedUrls = null;
        // A failed native pump may omit its last close notifications. End the
        // managed lifetimes (including development observers) outside the gate.
        DesktopWindow[] remaining;
        lock (gate)
        {
            state = DesktopSessionState.Stopped;
            remaining = windows.Values.ToArray();
            windows.Clear();
        }
        foreach (var window in remaining) window.Callbacks.Closed();
    }

    internal void WindowClosed(DesktopWindow window)
    {
        bool stop;
        lock (gate)
        {
            if (windows.TryGetValue(window.Id, out var current) && ReferenceEquals(current, window)) windows.Remove(window.Id);
            stop = exitOnLastWindowClose && windows.Count == 0 && state == DesktopSessionState.Running;
        }
        if (stop) _ = StopAsync();
    }

    private void RecordFailure(Exception error) { lock (gate) failure ??= error; }
    internal void Fail(Exception error)
    {
        using var scope = UiExecutionContext.Suppress();
        RecordFailure(error);
        BeginStopping();
        _ = StopAsync();
    }
}
