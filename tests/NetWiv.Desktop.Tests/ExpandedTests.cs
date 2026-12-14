using System.Diagnostics;
using System.Runtime.CompilerServices;
using NetWiv.Desktop;

internal static class ExpandedTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("document lease survives nested native queue and rejects stale mutation", NestedLease),
        ("document lease flows awaited continuation without contaminating independent work", AwaitedLease),
        ("stale close deferral vetoes and system close notifications remain admissible", StaleClose),
        ("stale guest shutdown cannot stop a live session", StaleShutdown),
        ("system cleanup remains serviceable after callback fault", FaultCleanupQueue),
        ("native window events are deferred and subscription disposal removes listeners", WindowEvents),
        ("detached subscriptions, close events and transient owners release closed windows", ClosedReferences),
        ("typed features report observed state and reject unsupported mutations", WindowFeatures),
        ("late state query cannot overwrite newer native normal bounds and state", SnapshotOrdering),
        ("advanced interactions use typed capabilities and owner cycle validation", AdvancedInteractions),
        ("engine option tokens are snapshotted before asynchronous creation", EngineOptionsSnapshot),
        ("DPI conversions preserve signed positions and deterministic rounding", Dpi),
        ("child reparent serializes ownership and preserves same-parent membership", ChildOwnership),
        ("failed reparent rolls back authority with a fresh source-owner document", ChildRollback),
        ("target shutdown during reparent settles and closes the moved child before its native parent", ChildReparentShutdown),
        ("revoked child close admission cannot destroy a live child", StaleChildClose),
        ("parent shutdown waits for admitted child creation and closes child once", ChildCreateShutdown),
        ("failed child creation does not prevent parent cleanup", ChildCreateFailureShutdown),
        ("startup and activation callbacks are released at the end of their lifetimes", StartupReferences),
        ("native pump exit retires views without final backend close callbacks", MissingCloseCallbacks),
        ("external native stop awaits lifecycle teardown before destroying native owners", ExternalStopLifecycle),
        ("partial lifecycle startup rolls back in reverse and rejects recursive shutdown waits", LifecycleRollback),
        ("explicit restart plan executes only after native teardown", RestartPlan),
        ("browser context options reject ambiguous and unsafe persistent keys", ContextValidation),
        ("monitor queries preserve native association and validate current window authority", MonitorQueries)
    ];

    private static void NestedLease()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var host = fixture.Backend.Windows.Single();
        var context = fixture.Activate(window);
        var operation = fixture.Session.InvokeForDocumentAsync(context, w => w.Host.SetTitleAsync("stale")).AsTask();
        fixture.Ui.Drain(); // Wrapper executed; native mutation is still queued.
        host.Callbacks.InvalidateDocument();
        fixture.Until(() => operation.IsCompleted);
        Check(operation.IsCanceled && host.Title != "stale" && fixture.Session.Failure is null, "Revoked nested work must be cancelled without faulting the session.");
        var unrelated = host.SetTitleAsync("independent").AsTask();
        fixture.Until(() => unrelated.IsCompleted);
        Check(host.Title == "independent", "A finished document scope must not contaminate unrelated work.");
        fixture.Until(() => host.Evaluations.Any(script => script.Contains("type:'closed'", StringComparison.Ordinal)));
    }

    private static void AwaitedLease()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var host = fixture.Backend.Windows.Single();
        var context = fixture.Activate(window);
        var continuation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = false;
        var operation = fixture.Session.InvokeForDocumentAsync(context, async w =>
        {
            entered = true;
            await continuation.Task;
            await w.Host.SetTitleAsync("late");
        }).AsTask();
        fixture.Until(() => entered);
        host.Callbacks.InvalidateDocument();
        continuation.SetResult();
        fixture.Until(() => operation.IsCompleted);
        Check(operation.IsCanceled && host.Title != "late", "Await must retain the original lease.");
        var cleanup = fixture.Ui.InvokeSystemAsync(() => 7).AsTask();
        fixture.Until(() => cleanup.IsCompleted);
        Check(cleanup.Result == 7 && fixture.Session.Failure is null, "Authority cancellation must not reject independent system work.");
    }

    private static void StaleClose()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var host = fixture.Backend.Windows.Single();
        var context = fixture.Activate(window);
        WindowCloseDeferral? decision = null;
        window.Closing += (_, args) => decision = args.GetDeferral();
        var close = fixture.Session.InvokeForDocumentAsync(context, w => w.RequestCloseAsync()).AsTask();
        fixture.Until(() => decision is not null);
        host.Callbacks.InvalidateDocument();
        decision!.Complete();
        fixture.Until(() => close.IsCompleted);
        Check(!close.Result && host.CloseCount == 0 && !window.IsClosed && fixture.Session.Failure is null,
            "A deferral cannot approve a close after its document authority expired.");
        var force = window.CloseAsync().AsTask();
        fixture.Until(() => force.IsCompleted);
        Check(host.CloseCount == 1, "Rejected guest close admission must not poison later trusted cleanup.");
    }

    private static void StaleShutdown()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var context = fixture.Activate(window);
        var operation = fixture.Session.InvokeForDocumentAsync(context, _ => fixture.Session.StopAsync()).AsTask();
        fixture.Ui.Drain();
        fixture.Backend.Windows[0].Callbacks.InvalidateDocument();
        fixture.Until(() => operation.IsCompleted);
        Check(operation.IsCanceled && fixture.Session.State == DesktopSessionState.Running, "Revoked shutdown must not commit session stopping.");
        var stop = fixture.Session.StopAsync().AsTask();
        fixture.Until(() => stop.IsCompleted);
        Check(stop.IsCompletedSuccessfully && fixture.Backend.Stops == 1, "Trusted stop must be retryable after rejected guest shutdown.");
    }

    private static void FaultCleanupQueue()
    {
        var dispatcher = new QueuedUiDispatcher(() => { });
        var faults = 0;
        dispatcher.Faulted += _ => faults++;
        dispatcher.Post(() => throw new InvalidOperationException("callback"));
        var abandoned = dispatcher.InvokeAsync(() => 1).AsTask();
        dispatcher.Drain();
        Check(abandoned.IsFaulted && faults == 1, "Callback fault must close ordinary admission.");
        Expect<InvalidOperationException>(() => dispatcher.InvokeAsync(() => 1));
        var cleanup = dispatcher.InvokeSystemAsync(() => 42).AsTask();
        dispatcher.Drain();
        Check(cleanup.Result == 42, "Faulted user work must leave the cleanup queue alive.");
        dispatcher.Stop();
        Expect<InvalidOperationException>(() => dispatcher.InvokeSystemAsync(() => 1));
    }

    private static void WindowEvents()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var host = fixture.Backend.Windows[0];
        var notifications = 0;
        using var registration = window.Subscribe(change =>
        {
            Check(!host.InsideNative, "Application events cannot execute in a native callback.");
            Check(change.Snapshot.ScaleFactor == 1.5, "Events carry native observed state.");
            notifications++;
        });
        host.InsideNative = true;
        host.Callbacks.WindowChanged!(new(WindowEventKind.ScaleChanged, host.Snapshot));
        host.InsideNative = false;
        Check(notifications == 0 && window.LastSnapshot == host.Snapshot, "Snapshot capture precedes deferred application delivery.");
        fixture.Until(() => notifications == 1);
        registration.Dispose();
        host.Callbacks.WindowChanged!(new(WindowEventKind.GeometryChanged, host.Snapshot));
        fixture.Ui.Drain();
        Check(notifications == 1, "Disposed registrations must not receive further events.");
    }

    private static void ClosedReferences()
    {
        using var fixture = new FeatureFixture();
        var transient = fixture.Create("transient");
        var released = CloseOwner(fixture, transient, dispose: true);
        var detached = CloseOwner(fixture, transient, dispose: false);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check(!released.Window.IsAlive && !detached.Window.IsAlive,
            "Neither a disposed nor an automatically detached token may retain a closed window.");
        var listener = CloseWithEvents(transient);
        GC.Collect();
        Check(!listener.IsAlive, "A closed window must release close-event listeners.");
        GC.KeepAlive(transient);
        GC.KeepAlive(released.Token);
        GC.KeepAlive(detached.Token);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Window, IDisposable Token) CloseOwner(FeatureFixture fixture, DesktopWindow transient, bool dispose)
    {
        var owner = fixture.Create("owner");
        var set = transient.SetOwnerAsync(owner).AsTask();
        fixture.Until(() => set.IsCompleted);
        Check(set.IsCompletedSuccessfully && transient.Owner == owner, "Expected an active owner.");
        var token = owner.Subscribe(_ => { });
        if (dispose) token.Dispose();
        owner.Callbacks.Closed();
        fixture.Backend.Windows.RemoveAll(host => host.Id == "owner");
        Check(transient.Owner is null, "A closed owner must no longer be visible.");
        return (new WeakReference(owner), token);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CloseWithEvents(DesktopWindow window)
    {
        var listener = new object();
        window.Closing += (_, _) => GC.KeepAlive(listener);
        window.CloseRequestFailed += (_, _) => GC.KeepAlive(listener);
        window.Callbacks.Closed();
        return new WeakReference(listener);
    }

    private static void WindowFeatures()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var size = window.SetSizeAsync(new(640.5, 480.25)).AsTask();
        fixture.Until(() => size.IsCompleted);
        var query = window.GetSnapshotAsync().AsTask();
        fixture.Until(() => query.IsCompleted);
        Check(query.Result.ClientSize == new LogicalSize(640.5, 480.25), "Queries return OS-observed logical client geometry.");
        var host = fixture.Backend.Windows[0];
        host.WindowCapabilities = WindowCapabilities.None;
        var unsupported = window.SetStateAsync(WindowState.Fullscreen).AsTask();
        fixture.Until(() => unsupported.IsCompleted);
        Check(unsupported.IsFaulted && unsupported.Exception!.InnerException is NotSupportedException && host.Snapshot.State == WindowState.Normal,
            "Unsupported state changes must not update a requested-state cache and pass.");
        Expect<ArgumentOutOfRangeException>(() => window.SetSizeAsync(new(double.NaN, 10)));
        Expect<ArgumentException>(() => window.SetSizeConstraintsAsync(new(new(500, 500), new(100, 100))));
        var devtools = window.WebView.SetDevToolsAsync(false).AsTask();
        fixture.Until(() => devtools.IsCompleted);
        Check(devtools.IsFaulted && devtools.Exception!.InnerException is NotSupportedException, "Opening devtools must not imply close support.");
        var data = window.WebView.ClearBrowsingDataAsync(BrowsingDataKinds.Cookies).AsTask();
        fixture.Until(() => data.IsCompleted);
        Check(host.ClearedData == BrowsingDataKinds.Cookies, "Browsing data operations use the context host.");
    }

    private static void Dpi()
    {
        Check(DpiCoordinates.ToPhysical(new LogicalPoint(-0.5, 0.5), 3) == new PhysicalPoint(-2, 2), "Signed midpoint rounding is away from zero.");
        Check(DpiCoordinates.ToLogical(new PhysicalPoint(-3, 6), 1.5) == new LogicalPoint(-2, 4), "Physical/logical local coordinates must preserve signs.");
        Expect<ArgumentOutOfRangeException>(() => DpiCoordinates.ToPhysical(new LogicalPoint(1, 1), double.NaN));
        Expect<OverflowException>(() => DpiCoordinates.ToPhysical(new LogicalPoint(double.MaxValue, 1), 2));
    }

    private static void SnapshotOrdering()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main"); var host = fixture.Backend.Windows[0];
        host.NextSnapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var query = window.GetSnapshotAsync().AsTask();
        fixture.Until(() => host.SnapshotQueries == 1);
        var normal = host.Snapshot with { ClientSize = new(720, 540), Position = new(200, -100) };
        var maximized = normal with { State = WindowState.Maximized, ClientSize = new(1900, 1000) };
        host.Callbacks.WindowChanged!(new(WindowEventKind.GeometryChanged, normal));
        host.Callbacks.WindowChanged!(new(WindowEventKind.StateChanged, maximized));
        Check(window.LastNormalSnapshot == normal, "Normal bounds must capture before deferred delivery or close.");
        host.NextSnapshot.SetResult(host.Snapshot);
        fixture.Until(() => query.IsCompleted);
        Check(window.LastSnapshot == maximized && window.LastNormalSnapshot == normal,
            "A late older query continuation must not overwrite newer native state or normal bounds.");
    }

    private static void AdvancedInteractions()
    {
        using var fixture = new FeatureFixture();
        var a = fixture.Create("a"); var b = fixture.Create("b");
        var cursor = a.SetCursorAsync(CursorIcon.Crosshair).AsTask();
        fixture.Until(() => cursor.IsCompleted);
        Check(fixture.Backend.Windows[0].Cursor == CursorIcon.Crosshair, "Cursor uses the typed native interaction host.");
        var owner = a.SetOwnerAsync(b).AsTask();
        fixture.Until(() => owner.IsCompleted);
        Check(owner.IsCompletedSuccessfully && ReferenceEquals(a.Owner, b), "Native ownership publishes after a successful adapter result.");
        var cycle = b.SetOwnerAsync(a).AsTask();
        fixture.Until(() => cycle.IsCompleted);
        Check(cycle.IsFaulted && cycle.Exception!.InnerException is ArgumentException, "Native owner cycles must be rejected before mutation.");
        Expect<ArgumentOutOfRangeException>(() => a.SetTaskbarProgressAsync(new(TaskbarProgressState.Normal, double.NaN)));
        var unsupported = a.SetVisibleOnAllWorkspacesAsync(true).AsTask();
        fixture.Until(() => unsupported.IsCompleted);
        Check(unsupported.IsFaulted && unsupported.Exception!.InnerException is NotSupportedException, "Absent advanced capabilities cannot pass as no-ops.");
        var print = a.WebView.ShowPrintDialogAsync().AsTask();
        fixture.Until(() => print.IsCompleted);
        Check(fixture.Backend.Windows[0].PrintRequests == 1, "Print submission routes to the supported native dialog.");
        var agent = a.WebView.SetUserAgentAsync("fixture-agent").AsTask();
        fixture.Until(() => agent.IsCompleted);
        Check(fixture.Backend.Windows[0].UserAgent == "fixture-agent", "Appearance mutators use typed adapters.");
    }

    private static void EngineOptionsSnapshot()
    {
        using var fixture = new FeatureFixture();
        var tokens = new List<string> { "--fixture=original value" };
        var creation = fixture.Session.CreateWindowAsync(new WindowOptions(), new WebViewOptions
        {
            Context = new() { AdditionalBrowserArguments = tokens, Proxy = new("http://proxy.invalid:8080/") }
        }).AsTask();
        tokens[0] = "--fixture=changed";
        fixture.Until(() => creation.IsCompleted);
        Check(fixture.Backend.Options.Single().Context!.AdditionalBrowserArguments.Single() == "--fixture=original value",
            "Mutable caller token arrays must not change native startup or context identity after admission.");
        Expect<ArgumentException>(() => FeatureValidation.WebView(new() { Context = new() { Proxy = new("http://user@proxy.invalid/") } }));
        Expect<ArgumentException>(() => FeatureValidation.WebView(new() { UserAgent = "header\r\ninjected" }));
    }

    private static void ChildOwnership()
    {
        using var fixture = new FeatureFixture();
        var a = fixture.Create("a"); var b = fixture.Create("b"); var c = fixture.Create("c");
        var created = a.CreateWebViewAsync("child", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => created.IsCompleted);
        var child = created.Result;
        var native = fixture.Backend.Windows[0].Children.Single();
        native.Activate();
        var same = child.ReparentAsync(a, new(5, 6, 150, 160)).AsTask();
        fixture.Until(() => same.IsCompleted);
        Check(a.WebViews.Contains(child) && native.Reparents == 0 && native.Bounds.X == 5, "Same-parent reparent must preserve membership and only resize.");
        var gate = native.NextReparent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = child.ReparentAsync(b, new(1, 2, 100, 100)).AsTask();
        fixture.Until(() => native.Reparents == 1);
        var second = child.ReparentAsync(c, new(3, 4, 100, 100)).AsTask();
        gate.SetResult();
        fixture.Until(() => first.IsCompleted && second.IsCompleted);
        Check(first.IsCompletedSuccessfully && second.IsCompletedSuccessfully && ReferenceEquals(child.Parent, c)
            && !a.WebViews.Contains(child) && !b.WebViews.Contains(child) && c.WebViews.Contains(child),
            "Queued reparents must capture current owner after admission to the ownership gate.");
        var intermediateClose = b.CloseAsync().AsTask();
        fixture.Until(() => intermediateClose.IsCompleted);
        Check(native.CloseCount == 0, "Closing an intermediate former owner must not destroy the moved child.");
        var finalClose = c.CloseAsync().AsTask();
        fixture.Until(() => finalClose.IsCompleted);
        Check(native.CloseCount == 1 && child.IsClosed, "Current parent closes owned child exactly once.");
    }

    private static void ChildRollback()
    {
        using var fixture = new FeatureFixture();
        var a = fixture.Create("a"); var b = fixture.Create("b");
        var creation = a.CreateWebViewAsync("child", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => creation.IsCompleted);
        var child = creation.Result; var native = fixture.Backend.Windows[0].Children.Single();
        var previous = native.Activate();
        var oldLifetime = child.DocumentLifetime;
        native.FailNextReparent = true;
        var move = child.ReparentAsync(b, new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => move.IsCompleted);
        Check(move.IsFaulted && ReferenceEquals(child.Parent, a) && a.WebViews.Contains(child) && !b.WebViews.Contains(child)
            && oldLifetime.IsCancellationRequested && native.Activation!.Epoch != previous.Epoch
            && child.IsDocumentCurrent(native.Activation.Epoch), "Rollback must restore source ownership with fresh authority.");
    }

    private static void ChildCreateShutdown()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main"); var host = fixture.Backend.Windows[0];
        host.DeferChild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = window.CreateWebViewAsync("child", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => host.Children.Count == 1);
        var close = window.CloseAsync().AsTask();
        fixture.Until(() => window.IsClosed);
        Check(!close.IsCompleted && host.CloseCount == 0, "Parent native destruction must wait for its creating child.");
        host.DeferChild.SetResult(host.Children[0]);
        fixture.Until(() => creation.IsCompleted && close.IsCompleted);
        Check(creation.IsFaulted && close.IsCompletedSuccessfully && host.Children[0].CloseCount == 1 && host.CloseCount == 1,
            "Late child creation must be cleaned before parent native destruction.");
    }

    private static void ChildCreateFailureShutdown()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main"); var host = fixture.Backend.Windows[0];
        host.DeferChild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var creation = window.CreateWebViewAsync("failing-child", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => host.Children.Count == 1);
        var close = window.CloseAsync().AsTask();
        fixture.Until(() => window.IsClosed);
        host.DeferChild.SetException(new InvalidOperationException("native creation already rolled back"));
        fixture.Until(() => creation.IsCompleted && close.IsCompleted);
        Check(creation.IsFaulted && close.IsCompletedSuccessfully && host.CloseCount == 1 && fixture.Session.Failure is null,
            "A creation failure with no native host must not prevent the parent's remaining cleanup.");
    }

    private static void ChildReparentShutdown()
    {
        using var fixture = new FeatureFixture();
        var source = fixture.Create("source"); var target = fixture.Create("target");
        var created = source.CreateWebViewAsync("moving", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => created.IsCompleted);
        var child = created.Result;
        var native = fixture.Backend.Windows[0].Children.Single();
        native.Activate();
        var gate = native.NextReparent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var move = child.ReparentAsync(target, new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => native.Reparents == 1);
        var close = target.CloseAsync().AsTask();
        fixture.Until(() => target.IsClosed);
        Check(!close.IsCompleted && fixture.Backend.Windows[1].CloseCount == 0, "Target must retain native parent while its incoming child transaction settles.");
        gate.SetResult();
        fixture.Until(() => move.IsCompleted && close.IsCompleted);
        Check(move.IsFaulted && close.IsCompletedSuccessfully && child.IsClosed && native.CloseCount == 1
            && !source.WebViews.Contains(child) && !target.WebViews.Contains(child), "Late moved child must close once and leave neither owner registry populated.");
    }

    private static void StaleChildClose()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var created = window.CreateWebViewAsync("child", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => created.IsCompleted);
        var child = created.Result; var native = fixture.Backend.Windows[0].Children.Single();
        var activation = native.Activate();
        var context = new EndpointContext(window.Id, Fixture.Local, activation.Epoch)
        {
            WebViewId = child.Id,
            DocumentLifetime = child.DocumentLifetime
        };
        var close = fixture.Session.InvokeForDocumentAsync(context, _ => child.CloseAsync()).AsTask();
        fixture.Ui.Drain();
        native.Invalidate();
        fixture.Until(() => close.IsCompleted);
        Check(close.IsCanceled && !child.IsClosed && native.CloseCount == 0 && fixture.Session.Failure is null,
            "Child close must validate the original document before changing its lifetime.");
        var forced = child.CloseAsync().AsTask();
        fixture.Until(() => forced.IsCompleted);
        Check(forced.IsCompletedSuccessfully && native.CloseCount == 1, "Trusted child cleanup must remain retryable after revoked guest admission.");
    }

    private static void StartupReferences()
    {
        var session = new DesktopSession(new DeferredBackend(), new(), new());
        var ui = new QueuedUiDispatcher(() => { });
        var (context, startup) = CreateContext(session);
        context.Start(ui, Fixture.Local);
        ui.Drain();
        session.WaitForStartupAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        GC.Collect();
        Check(!startup.IsAlive, "A running backend retained a completed startup callback.");
        var activation = SubscribeActivation(session);
        context.Stopped();
        GC.Collect();
        Check(!activation.IsAlive, "A stopped session retained activation handlers.");
        GC.KeepAlive(context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (DesktopBackendContext, WeakReference) CreateContext(DesktopSession session)
    {
        var payload = new object();
        return (new DesktopBackendContext(session, _ => { GC.KeepAlive(payload); return ValueTask.CompletedTask; }), new WeakReference(payload));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference SubscribeActivation(DesktopSession session)
    {
        var payload = new object();
        session.Reopened += () => GC.KeepAlive(payload);
        session.OpenedUrls += _ => GC.KeepAlive(payload);
        return new WeakReference(payload);
    }

    private static void MissingCloseCallbacks()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var created = window.CreateWebViewAsync("child", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => created.IsCompleted);
        var child = created.Result;
        fixture.Session.End();
        Check(window.IsClosed && child.IsClosed && window.Lifetime.IsCancellationRequested && child.Lifetime.IsCancellationRequested,
            "Native shutdown must retire lifetime tokens even if the native loop omitted close callbacks.");
        Check(window.WebViews.Count == 1 && fixture.Backend.Windows.Single().CloseCount == 0,
            "Ending a stopped pump must detach children without calling into the native host.");
        Expect<KeyNotFoundException>(() => fixture.Session.GetWebView(child.Id));
    }

    private static void ExternalStopLifecycle()
    {
        var trace = new List<string>();
        using var backend = new LifecycleBackend(trace);
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.Lifecycles.Add(new TraceLifecycle("a", trace));
        builder.Lifecycles.Add(new TraceLifecycle("b", trace));
        using var app = builder.Build();
        app.Run(_ => { trace.Add("startup"); backend.RequestStop(); return ValueTask.CompletedTask; });
        Check(trace.SequenceEqual(["start:a", "start:b", "startup", "stop:b", "stop:a", "native-destroy"]),
            "External native stop must stop lifecycles in reverse while native owners and cleanup queue live.");
    }

    private static void LifecycleRollback()
    {
        var trace = new List<string>();
        using var backend = new LifecycleBackend(trace);
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.Lifecycles.Add(new TraceLifecycle("a", trace));
        builder.Lifecycles.Add(new TraceLifecycle("b", trace, failStart: true, testRecursiveStop: true));
        using var app = builder.Build();
        Expect<InvalidOperationException>(() => app.Run(_ => { trace.Add("unexpected-startup"); return ValueTask.CompletedTask; }));
        Check(trace.SequenceEqual(["start:a", "start:b", "stop:b", "recursive-rejected", "stop:a", "native-destroy"]),
            "Partial startup must rollback once in reverse and reject lifecycle self-await deadlocks.");
    }

    private static void RestartPlan()
    {
        var trace = new List<string>();
        using var backend = new LifecycleBackend(trace);
        var restart = new RestartHandler(trace);
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.RestartHandler = restart;
        using var app = builder.Build();
        var arguments = new List<string> { "--restart-fixture" };
        app.Run(session => session.RequestRestartAsync(new(Environment.ProcessPath!, arguments)));
        Check(trace.SequenceEqual(["native-destroy", "restart"]) && restart.Plan?.Arguments.Single() == "--restart-fixture",
            "Restart handler must receive an explicit immutable plan only after the native pump exits.");
    }

    private static void ContextValidation()
    {
        Expect<ArgumentException>(() => FeatureValidation.WebView(new() { Context = new() { ProfileId = "../escape" } }));
        Expect<ArgumentException>(() => FeatureValidation.WebView(new() { Context = new() { Directory = Path.GetTempPath() } }));
        Expect<ArgumentException>(() => FeatureValidation.WebView(new() { Context = new() { Ephemeral = false, Directory = "relative" } }));
        Expect<ArgumentException>(() => FeatureValidation.WebView(new() { Context = new(), ProfileDirectory = Path.GetTempPath() }));
        FeatureValidation.WebView(new() { Context = new() { Ephemeral = false, Directory = null, ProfileId = "os-managed" } });
    }

    private static void MonitorQueries()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var current = fixture.Session.GetCurrentMonitorAsync(window).AsTask();
        fixture.Until(() => current.IsCompleted);
        Check(current.Result?.Id == "right" && fixture.Backend.Windows[0].Snapshot.Position?.X < 0,
            "Current-monitor must use native window association rather than deriving it from global window position.");
        var point = fixture.Session.GetMonitorFromPointAsync(new(-25, 50)).AsTask();
        fixture.Until(() => point.IsCompleted);
        Check(point.Result?.Id == "left", "Point lookup must preserve signed physical desktop coordinates.");
        var outside = fixture.Session.GetMonitorFromPointAsync(new(1000, 1000)).AsTask();
        fixture.Until(() => outside.IsCompleted);
        Check(outside.Result is null, "A point outside all displays must not silently select the nearest monitor.");
        var context = fixture.Activate(window);
        var calls = fixture.Backend.CurrentMonitorQueries;
        var guarded = fixture.Session.InvokeForDocumentAsync(context, _ => fixture.Session.GetCurrentMonitorAsync(window)).AsTask();
        fixture.Ui.Drain();
        fixture.Ui.Drain(); // Native backend query is in the second nested queue, not yet executed.
        fixture.Backend.Windows[0].Callbacks.InvalidateDocument();
        fixture.Until(() => guarded.IsCompleted);
        Check(guarded.IsCanceled && fixture.Backend.CurrentMonitorQueries == calls && fixture.Session.Failure is null,
            "A revoked guest monitor query must be rejected in the final native turn without faulting the session.");
        using var other = new FeatureFixture();
        var foreign = other.Create("foreign");
        Expect<ArgumentException>(() => fixture.Session.GetCurrentMonitorAsync(foreign).AsTask().GetAwaiter().GetResult());
        var close = window.CloseAsync().AsTask();
        fixture.Until(() => close.IsCompleted);
        var replacement = fixture.Create("main");
        var old = fixture.Session.GetCurrentMonitorAsync(window).AsTask();
        fixture.Until(() => old.IsCompleted);
        Check(old.IsFaulted && old.Exception!.InnerException is ObjectDisposedException,
            "A closed instance cannot query a replacement that reused its window ID.");
        var live = fixture.Session.GetCurrentMonitorAsync(replacement).AsTask();
        fixture.Until(() => live.IsCompleted);
        Check(live.Result?.Id == "right", "The replacement's own native window must remain queryable.");
        fixture.Backend.EnvironmentCapabilities = DesktopCapabilities.Monitors;
        var unsupported = fixture.Session.GetMonitorFromPointAsync(new(0, 0)).AsTask();
        fixture.Until(() => unsupported.IsCompleted);
        Check(unsupported.IsFaulted && unsupported.Exception!.InnerException is NotSupportedException,
            "Monitor enumeration support must not imply optional native lookup support.");
    }

    internal static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    internal static void Expect<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
}

internal sealed class FeatureFixture : IDisposable
{
    private int wakes;
    internal QueuedUiDispatcher Ui { get; }
    internal int Wakes => Volatile.Read(ref wakes);
    internal FeatureBackend Backend { get; }
    internal DesktopSession Session { get; }
    internal FeatureFixture()
    {
        Ui = new(() => Interlocked.Increment(ref wakes), drainBudget: 1);
        Backend = new(Ui);
        Session = new(Backend, new(), new(), exitOnLastWindowClose: false);
        Session.Start(Ui, Fixture.Local);
    }
    internal DesktopWindow Create(string id)
    {
        var created = Session.CreateWindowAsync(new WindowOptions { Id = id }).AsTask();
        Until(() => created.IsCompleted);
        return created.GetAwaiter().GetResult();
    }
    internal EndpointContext Activate(DesktopWindow window)
    {
        var activation = Backend.Windows.Single(host => host.Id == window.Id).Activate();
        return new(window.Id, Fixture.Local, activation.Epoch) { WebViewId = window.WebViewId, DocumentLifetime = window.DocumentLifetime };
    }
    internal void Until(Func<bool> done)
    {
        var timeout = Stopwatch.StartNew();
        while (!done() && timeout.Elapsed < TimeSpan.FromSeconds(5)) { Ui.Drain(); Thread.Sleep(1); }
        ExpandedTests.Check(done(), "Expanded runtime fixture timed out.");
    }
    internal void DrainPending()
    {
        var reached = false;
        Ui.Post(() => reached = true);
        Until(() => reached);
    }
    public void Dispose() => Session.End();
}

internal sealed class FeatureBackend(QueuedUiDispatcher ui) : IDesktopBackend, IDesktopEnvironmentHost
{
    internal List<FeatureHost> Windows { get; } = [];
    internal List<WebViewOptions> Options { get; } = [];
    internal int Stops { get; private set; }
    internal int CurrentMonitorQueries { get; private set; }
    internal DesktopCapabilities EnvironmentCapabilities { get; set; } = DesktopCapabilities.Monitors
        | DesktopCapabilities.CurrentMonitor | DesktopCapabilities.MonitorFromPoint;
    private static readonly DesktopMonitor[] monitors =
    [
        new("left", new(-200, 0), new(200, 100), new(-200, 0), new(200, 90), 1.5, false),
        new("right", new(0, 0), new(200, 100), new(0, 0), new(200, 90), 1, true)
    ];
    public DesktopCapabilities Capabilities => EnvironmentCapabilities;
    public ValueTask<IReadOnlyList<DesktopMonitor>> GetMonitorsAsync() => ui.InvokeAsync<IReadOnlyList<DesktopMonitor>>(() => monitors);
    public ValueTask<DesktopMonitor?> GetCurrentMonitorAsync(IWindowHost window) => ui.InvokeAsync<DesktopMonitor?>(() =>
    {
        if (window is not FeatureHost host || !Windows.Contains(host) || host.CloseCount != 0) throw new ObjectDisposedException(nameof(window));
        CurrentMonitorQueries++;
        return monitors[1];
    });
    public ValueTask<DesktopMonitor?> GetMonitorFromPointAsync(PhysicalPoint point) => ui.InvokeAsync(() => monitors.FirstOrDefault(monitor =>
        point.X >= monitor.Position.X && (long)point.X < (long)monitor.Position.X + monitor.Size.Width
        && point.Y >= monitor.Position.Y && (long)point.Y < (long)monitor.Position.Y + monitor.Size.Height));
    public ValueTask HideApplicationAsync() => throw new NotSupportedException();
    public ValueTask ShowApplicationAsync() => throw new NotSupportedException();
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default)
    {
        var host = new FeatureHost(window.Id, ui, callbacks);
        Options.Add(webView);
        Windows.Add(host);
        return ValueTask.FromResult<IWindowHost>(host);
    }
    public void RequestStop() => Stops++;
    public void Run(DesktopBackendContext context) => throw new NotSupportedException();
}

internal sealed class FeatureHost(string id, QueuedUiDispatcher ui, WebViewCallbacks callbacks)
    : IWindowHost, IWindowFeaturesHost, IWebViewHost, IWebViewFeaturesHost, IChildWebViewFactory, IWebViewBrowsingDataHost,
        IWindowInteractionHost, IWebViewAppearanceHost, IWebViewPrintHost, IWebViewInputHost
{
    internal string Id { get; } = id;
    internal WebViewCallbacks Callbacks { get; } = callbacks;
    internal string Title { get; private set; } = "initial";
    internal int CloseCount { get; private set; }
    internal bool InsideNative { get; set; }
    internal List<string> Evaluations { get; } = [];
    internal List<FeatureChild> Children { get; } = [];
    internal TaskCompletionSource<IChildWebViewHost>? DeferChild { get; set; }
    internal BrowsingDataKinds ClearedData { get; private set; }
    internal TaskCompletionSource<WindowSnapshot>? NextSnapshot { get; set; }
    internal int SnapshotQueries { get; private set; }
    internal CursorIcon Cursor { get; private set; }
    internal int PrintRequests { get; private set; }
    internal string? UserAgent { get; private set; }
    internal List<WebViewFocusDirection> FocusMoves { get; } = [];
    internal ExternalDropMode DropMode { get; private set; } = ExternalDropMode.Browser;
    public WebViewInputCapabilities InputCapabilities { get; set; } = WebViewInputCapabilities.Focus
        | WebViewInputCapabilities.FocusTraversal | WebViewInputCapabilities.FocusEvents | WebViewInputCapabilities.DisableExternalDrop;
    internal WindowCapabilities WindowCapabilities { get; set; } = (WindowCapabilities)4095;
    internal WindowSnapshot Snapshot { get; private set; } = new(new(-100, 20), new(1010, 740), new(1000, 700), 1.5, WindowState.Normal, true, false, true, true, false, true);
    public IWebViewHost WebView => this;
    WindowCapabilities IWindowFeaturesHost.Capabilities => WindowCapabilities;
    WebViewCapabilities IWebViewFeaturesHost.Capabilities => WebViewCapabilities.History | WebViewCapabilities.Zoom | WebViewCapabilities.DevTools | WebViewCapabilities.ChildViews;
    public BrowsingDataKinds SupportedDataKinds => BrowsingDataKinds.All;
    WindowInteractionCapabilities IWindowInteractionHost.Capabilities => WindowInteractionCapabilities.CursorIcon | WindowInteractionCapabilities.Owner;
    WebViewAppearanceCapabilities IWebViewAppearanceHost.Capabilities => WebViewAppearanceCapabilities.UserAgent | WebViewAppearanceCapabilities.BackgroundColor;
    WebViewPrintCapabilities IWebViewPrintHost.Capabilities => WebViewPrintCapabilities.SystemDialog;
    internal DocumentActivation Activate() => Callbacks.CommitDocument(Fixture.Local, "native-main-" + Id);
    private async ValueTask Native(Action action) => await ui.InvokeAsync(() => { InsideNative = true; try { action(); return true; } finally { InsideNative = false; } });
    public ValueTask SetTitleAsync(string title) => Native(() => Title = title);
    public ValueTask SetBoundsAsync(int width, int height) => SetClientSizeAsync(new(width, height));
    public ValueTask SetClientSizeAsync(LogicalSize size) => Native(() => Snapshot = Snapshot with { ClientSize = size });
    public ValueTask ShowAsync() => SetVisibleAsync(true);
    public ValueTask FocusAsync() => Native(() => Snapshot = Snapshot with { Focused = true });
    public ValueTask FocusAsync(WebViewFocusDirection direction) => Native(() => FocusMoves.Add(direction));
    public ValueTask SetExternalDropModeAsync(ExternalDropMode mode) => Native(() => DropMode = mode);
    public ValueTask CloseAsync() => Native(() => { CloseCount++; Callbacks.Closed(); });
    public ValueTask NavigateAsync(Uri destination) => Native(Callbacks.InvalidateDocument);
    public ValueTask EvaluateAsync(string script) => Native(() => Evaluations.Add(script));
    public ValueTask EvaluateDocumentAsync(string nonce, string script) => EvaluateAsync(script);
    public ValueTask<WindowSnapshot> GetSnapshotAsync()
    {
        SnapshotQueries++;
        return NextSnapshot is { } deferred ? new(deferred.Task) : ui.InvokeAsync(() => Snapshot);
    }
    public ValueTask SetPositionAsync(PhysicalPoint position) => Native(() => Snapshot = Snapshot with { Position = position });
    public ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints) => Native(() => { });
    public ValueTask SetStateAsync(WindowState state) => Native(() => Snapshot = Snapshot with { State = state });
    public ValueTask SetVisibleAsync(bool visible) => Native(() => Snapshot = Snapshot with { Visible = visible });
    public ValueTask SetDecorationsAsync(bool decorated) => Native(() => Snapshot = Snapshot with { Decorated = decorated });
    public ValueTask SetResizableAsync(bool resizable) => Native(() => Snapshot = Snapshot with { Resizable = resizable });
    public ValueTask SetAlwaysOnTopAsync(bool topmost) => Native(() => Snapshot = Snapshot with { AlwaysOnTop = topmost });
    public ValueTask SetEnabledAsync(bool enabled) => Native(() => Snapshot = Snapshot with { Enabled = enabled });
    public ValueTask CenterAsync() => Native(() => Snapshot = Snapshot with { Position = new(0, 0) });
    public ValueTask SetEffectsAsync(WindowEffect effect) => Native(() => { });
    ValueTask<WebViewSnapshot> IWebViewFeaturesHost.GetSnapshotAsync() => ui.InvokeAsync(() => new WebViewSnapshot(Fixture.Local, false, false, false, 1, null));
    public ValueTask ReloadAsync() => Native(Callbacks.InvalidateDocument);
    public ValueTask StopAsync() => Native(() => { });
    public ValueTask GoBackAsync() => Native(() => { });
    public ValueTask GoForwardAsync() => Native(() => { });
    public ValueTask SetZoomAsync(double factor) => Native(() => { });
    public ValueTask SetDevToolsAsync(bool open) => Native(() => { });
    public ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds) => Native(() => ClearedData = kinds);
    public ValueTask SetCursorAsync(CursorIcon icon) => Native(() => Cursor = icon);
    public ValueTask SetCursorVisibleAsync(bool visible) => throw new NotSupportedException();
    public ValueTask SetCursorPositionAsync(PhysicalPoint position) => throw new NotSupportedException();
    public ValueTask SetCursorGrabAsync(CursorGrabMode mode) => throw new NotSupportedException();
    public ValueTask SetHitTestVisibleAsync(bool visible) => throw new NotSupportedException();
    public ValueTask BeginMoveDragAsync() => throw new NotSupportedException();
    public ValueTask BeginResizeDragAsync(ResizeEdge edge) => throw new NotSupportedException();
    public ValueTask SetAttentionAsync(UserAttentionKind kind, bool requested) => throw new NotSupportedException();
    public ValueTask SetTaskbarProgressAsync(TaskbarProgress progress) => throw new NotSupportedException();
    public ValueTask SetBadgeAsync(string? text) => throw new NotSupportedException();
    public ValueTask SetVisibleOnAllWorkspacesAsync(bool visible) => throw new NotSupportedException();
    public ValueTask SetTitleBarStyleAsync(WindowTitleBarStyle style) => throw new NotSupportedException();
    public ValueTask SetOwnerAsync(IWindowHost? owner) => Native(() => { });
    public ValueTask SetUserAgentAsync(string? value) => Native(() => UserAgent = value);
    public ValueTask SetBackgroundColorAsync(RgbaColor color) => Native(() => { });
    public ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog) => Native(() => PrintRequests++);
    public ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds, WebViewCallbacks childCallbacks, CancellationToken beforeAdmission = default)
    {
        var child = new FeatureChild(this, ui, childCallbacks, bounds);
        Children.Add(child);
        return DeferChild is { } deferred ? new(deferred.Task) : ValueTask.FromResult<IChildWebViewHost>(child);
    }
}

internal sealed class FeatureChild(IWindowHost parent, QueuedUiDispatcher ui, WebViewCallbacks callbacks, LogicalRect bounds)
    : IChildWebViewHost, IWebViewFeaturesHost
{
    public IWindowHost Parent { get; private set; } = parent;
    internal LogicalRect Bounds { get; private set; } = bounds;
    internal TaskCompletionSource? NextReparent { get; set; }
    internal TaskCompletionSource? NextBounds { get; set; }
    internal TaskCompletionSource? NextClose { get; set; }
    internal int BoundsRequests { get; private set; }
    internal bool FailNextReparent { get; set; }
    internal int Reparents { get; private set; }
    internal int Refreshes { get; private set; }
    internal Action? DuringNativeReparent { get; set; }
    internal int CloseCount { get; private set; }
    internal DocumentActivation? Activation { get; private set; }
    public WebViewCapabilities Capabilities => WebViewCapabilities.Reparent | WebViewCapabilities.History;
    internal DocumentActivation Activate()
    {
        var activation = callbacks.CommitDocument(Fixture.Local, "native-child-nonce");
        if (!activation.IsDeferred) Activation = activation;
        return activation;
    }
    internal void Invalidate() => callbacks.InvalidateDocument();
    public async ValueTask ReparentAsync(IWindowHost destination, LogicalRect nextBounds)
    {
        await ui.InvokeAsync(() => { Reparents++; return true; });
        if (NextReparent is { } gate) { NextReparent = null; await gate.Task; }
        await ui.InvokeAsync(() =>
        {
            if (FailNextReparent) { FailNextReparent = false; throw new InvalidOperationException("native rollback fixture"); }
            Parent = destination; Bounds = nextBounds; DuringNativeReparent?.Invoke(); return true;
        });
    }
    public ValueTask RefreshDocumentAsync() { Refreshes++; Activate(); return ValueTask.CompletedTask; }
    public async ValueTask CloseAsync()
    {
        await ui.InvokeAsync(() => { if (CloseCount == 0) { CloseCount++; callbacks.Closed(); } return true; });
        if (NextClose is { } gate) { NextClose = null; await gate.Task; }
    }
    public async ValueTask SetBoundsAsync(LogicalRect value)
    {
        BoundsRequests++;
        if (NextBounds is { } gate) { NextBounds = null; await gate.Task; }
        await ui.InvokeAsync(() => { Bounds = value; return true; });
    }
    public ValueTask SetVisibleAsync(bool visible) => ValueTask.CompletedTask;
    public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
    public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
    public ValueTask EvaluateDocumentAsync(string nonce, string script) => ValueTask.CompletedTask;
    public ValueTask<WebViewSnapshot> GetSnapshotAsync() => ValueTask.FromResult(new WebViewSnapshot(Fixture.Local, false, false, false, 1, null));
    public ValueTask ReloadAsync() => ValueTask.CompletedTask;
    public ValueTask StopAsync() => ValueTask.CompletedTask;
    public ValueTask GoBackAsync() => ValueTask.CompletedTask;
    public ValueTask GoForwardAsync() => ValueTask.CompletedTask;
    public ValueTask SetZoomAsync(double factor) => ValueTask.CompletedTask;
    public ValueTask SetDevToolsAsync(bool open) => throw new NotSupportedException();
}

internal sealed class LifecycleBackend(List<string> trace) : IDesktopBackend, IDisposable
{
    private readonly AutoResetEvent signal = new(false);
    private QueuedUiDispatcher? dispatcher;
    private DesktopBackendContext? context;
    private bool stopped;
    private bool stopping;
    public void Run(DesktopBackendContext value)
    {
        context = value;
        dispatcher = new(() => signal.Set());
        context.Start(dispatcher, Fixture.Local);
        var timeout = Stopwatch.StartNew();
        while (!stopped && timeout.Elapsed < TimeSpan.FromSeconds(5)) { signal.WaitOne(10); dispatcher.Drain(); }
        ExpandedTests.Check(stopped, "Lifecycle native fixture did not stop.");
        context.Stopped();
    }
    public void RequestStop() => dispatcher!.PostSystem(() => _ = StopNativeAsync());
    private async Task StopNativeAsync()
    {
        if (stopping) return;
        stopping = true;
        await context!.PrepareStopAsync();
        await dispatcher!.InvokeSystemAsync(() => { trace.Add("native-destroy"); stopped = true; dispatcher!.Stop(); return true; });
    }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions view, WebViewCallbacks callbacks, CancellationToken token = default) => throw new NotSupportedException();
    public void Dispose() => signal.Dispose();
}

internal sealed class TraceLifecycle(string name, List<string> trace, bool failStart = false, bool testRecursiveStop = false) : IDesktopLifecycle
{
    public ValueTask StartAsync(DesktopSession session, CancellationToken cancellationToken)
    {
        trace.Add("start:" + name);
        if (failStart) throw new InvalidOperationException("startup fixture");
        return ValueTask.CompletedTask;
    }
    public async ValueTask StopAsync(DesktopSession session, CancellationToken cancellationToken)
    {
        await session.Dispatcher.InvokeAsync(() => { trace.Add("stop:" + name); return true; });
        if (testRecursiveStop)
        {
            ExpandedTests.Expect<InvalidOperationException>(() => session.StopAsync());
            trace.Add("recursive-rejected");
            session.RequestStop();
        }
    }
}

internal sealed class RestartHandler(List<string> trace) : IDesktopRestartHandler
{
    internal DesktopRestartPlan? Plan { get; private set; }
    public void Restart(DesktopRestartPlan plan) { Plan = plan; trace.Add("restart"); }
}
