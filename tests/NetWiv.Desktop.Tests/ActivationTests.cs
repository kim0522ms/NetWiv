using NetWiv.Desktop;

internal static class ActivationTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("a startup failure after its own stop still fails the run", FailureAfterStop),
        ("an unrelated stop does not wait for a pending startup", StopDuringStartup),
        ("host activation waits until lifecycle and application startup return", StartupReadiness),
        ("host activation copies ordered URL batches rejects document ingress and uses ordinary admission", HostBoundary),
        ("stopping before startup readiness cancels activation without notifying application subscribers", StopBeforeReadiness),
        ("native activation buffers serial ordered batches through asynchronous startup readiness", NativeOrdering),
        ("native activation bounds admission and drains queued batches on shutdown", NativeBounds),
        ("native activation subscriber failures remain observable during shutdown", NativeFailure)
    ];

    private static void FailureAfterStop()
    {
        foreach (var request in new[] { false, true })
        {
            using var backend = new PumpBackend();
            using var application = DesktopApplication.CreateBuilder(backend).Build();
            var expected = new InvalidOperationException("synthetic startup failure");
            Exception? reported = null;
            try
            {
                application.Run(async session =>
                {
                    if (request) session.RequestStop(); else await session.StopAsync();
                    // The native loop is over. Give an early return from Run every chance to miss the failure.
                    await backend.Exited.Task.Observed();
                    await Task.Delay(100);
                    throw expected;
                });
            }
            catch (InvalidOperationException error) { reported = error.InnerException; }
            ExpandedTests.Check(ReferenceEquals(reported, expected), "Run returned success although its startup callback failed.");
        }
    }

    private static void StopDuringStartup()
    {
        using var backend = new PumpBackend();
        using var application = DesktopApplication.CreateBuilder(backend).Build();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        application.Run(async _ => { backend.RequestStop(); await pending.Task; });
        ExpandedTests.Check(!pending.Task.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(20),
            "Closing the application must not wait for an unfinished startup callback.");
        pending.SetResult();
    }

    private static void StartupReadiness()
    {
        using var backend = new PumpBackend();
        var lifecycle = new ReadinessLifecycle();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.Lifecycles.Add(lifecycle);
        using var application = builder.Build();
        Task? observer = null;
        var delivered = false;
        application.Run(session =>
        {
            ExpandedTests.Check(lifecycle.Wait is { IsCompleted: false }, "Readiness must remain pending inside application startup.");
            session.Reopened += () =>
            {
                ExpandedTests.Check(session.Dispatcher.CheckAccess() && !UiExecutionContext.IsSystem && UiExecutionContext.Current is null,
                    "Host activation subscribers run on an ordinary UI turn without framework or document authority.");
                delivered = true;
            };
            var activation = session.DispatchActivationAsync(Array.Empty<Uri>()).AsTask();
            ExpandedTests.Check(!activation.IsCompleted && !delivered, "Activation cannot race application handler registration during startup.");
            // Both waiters observe readiness through separate continuations. Stopping cancels one that has not run yet.
            observer = FinishAsync(session, Task.WhenAll(activation, lifecycle.Wait!));
            return ValueTask.CompletedTask;
        });
        observer!.GetAwaiter().GetResult();
        ExpandedTests.Check(delivered && lifecycle.Wait!.IsCompletedSuccessfully, "Readiness must complete after startup and deliver the buffered activation.");
    }

    private static async Task FinishAsync(DesktopSession session, Task activation)
    {
        try { await activation.ConfigureAwait(false); }
        finally { await session.StopAsync().ConfigureAwait(false); }
    }

    private static void HostBoundary()
    {
        using var fixture = new FeatureFixture();
        fixture.Session.CompleteStartup();
        IReadOnlyList<Uri>? received = null;
        fixture.Session.OpenedUrls += urls => received = urls;
        var first = new Uri("netwiv-test://first");
        var second = new Uri("netwiv-test://second");
        var input = new List<Uri> { first, second };
        var activation = fixture.Session.DispatchActivationAsync(input).AsTask();
        input.Clear();
        fixture.Pump.Until(activation);
        activation.GetAwaiter().GetResult();
        ExpandedTests.Check(received!.SequenceEqual(new[] { first, second }), "URL ordering and ownership must survive caller list mutation.");
        ExpandedTests.Expect<NotSupportedException>(() => ((IList<Uri>)received!)[0] = second);
        using (UiExecutionContext.Enter(new UiExecutionLease(() => true, CancellationToken.None)))
        {
            ExpandedTests.Expect<InvalidOperationException>(UiExecutionContext.RequireHostContext);
            ExpandedTests.Expect<InvalidOperationException>(() => fixture.Session.WaitForStartupAsync());
            ExpandedTests.Expect<InvalidOperationException>(() => fixture.Session.DispatchActivationAsync([first]).AsTask().GetAwaiter().GetResult());
        }
        ExpandedTests.Expect<ArgumentException>(() => fixture.Session.DispatchActivationAsync([new Uri("relative", UriKind.Relative)]).AsTask().GetAwaiter().GetResult());
        ExpandedTests.Expect<ArgumentException>(() => fixture.Session.DispatchActivationAsync(Enumerable.Repeat(first, 129).ToArray()).AsTask().GetAwaiter().GetResult());
        var reopened = 0;
        fixture.Session.Reopened += () => reopened++;
        Task pending;
        using (UiExecutionContext.System()) pending = fixture.Session.DispatchActivationAsync(Array.Empty<Uri>()).AsTask();
        fixture.Ui.CloseAdmission();
        var cleanup = fixture.Ui.InvokeSystemAsync(() => 7).AsTask();
        fixture.Pump.Until(Task.WhenAll(pending, cleanup));
        ExpandedTests.Check(pending.IsFaulted && reopened == 0 && cleanup.Result == 7 && fixture.Session.Failure is null,
            "Host activation must never inherit cleanup admission from its lifecycle consumer.");
    }

    private static void StopBeforeReadiness()
    {
        using var fixture = new FeatureFixture();
        var notified = false;
        fixture.Session.Reopened += () => notified = true;
        var ready = fixture.Session.WaitForStartupAsync();
        var activation = fixture.Session.DispatchActivationAsync(Array.Empty<Uri>()).AsTask();
        fixture.Session.BeginStopping();
        fixture.Session.CompleteStartup();
        fixture.Pump.Until(Task.WhenAll(ready, activation));
        ExpandedTests.Check(ready.IsCanceled && activation.IsCanceled && !notified && fixture.Session.Failure is null,
            "Stop or failed startup cannot leave a host activation consumer waiting or notify an unready application.");
    }

    private static void NativeOrdering()
    {
        using var fixture = new NativeActivationFixture();
        fixture.Context.Reopened();
        var batch = new List<Uri> { new("netwiv-test://first"), new("netwiv-test://second") };
        fixture.Context.OpenedUrls(batch);
        batch.Clear();
        fixture.Context.Reopened();
        fixture.Start();
        fixture.Pump.Until(fixture.StartupEntered.Task);
        fixture.Context.OpenedUrls([new("netwiv-test://last")]);
        var observed = new List<string>();
        void CheckScope() => ExpandedTests.Check(fixture.Ui.CheckAccess() && !UiExecutionContext.IsSystem && UiExecutionContext.Current is null,
            "Native activation handlers must run in an ordinary UI turn.");
        fixture.Session.Reopened += () => { CheckScope(); observed.Add("reopened"); };
        fixture.Session.OpenedUrls += urls => { CheckScope(); observed.Add(string.Join(',', urls.Select(uri => uri.Host))); };
        var reached = false;
        fixture.Ui.Post(() => reached = true);
        fixture.Pump.Until(() => reached);
        ExpandedTests.Check(observed.Count == 0, "Queued OS activations cannot precede asynchronous application handler registration.");
        fixture.ReleaseStartup();
        fixture.Pump.Until(() => observed.Count == 4);
        ExpandedTests.Check(observed.SequenceEqual(new[] { "reopened", "first,second", "reopened", "last" }) && fixture.Session.Failure is null,
            "One native consumer must preserve event order and copied URL batch order across readiness.");
    }

    private static void NativeBounds()
    {
        using (var overflow = new NativeActivationFixture())
        {
            ExpandedTests.Expect<ArgumentException>(() => overflow.Context.OpenedUrls([new("relative", UriKind.Relative)]));
            ExpandedTests.Expect<ArgumentException>(() => overflow.Context.OpenedUrls(Enumerable.Repeat(new Uri("netwiv-test://bounded"), 129).ToArray()));
            for (var index = 0; index < 32; index++) overflow.Context.Reopened();
            ExpandedTests.Check(overflow.Session.Failure is null, "Exactly 32 startup activations must fit without losing a batch.");
            overflow.Context.Reopened();
            ExpandedTests.Check(overflow.Session.Failure is InvalidOperationException, "Native queue overflow must fail explicitly instead of dropping an event.");
            ExpandedTests.Expect<InvalidOperationException>(overflow.Start);
        }
        using var stopping = new NativeActivationFixture();
        stopping.Start();
        stopping.Pump.Until(stopping.StartupEntered.Task);
        var notified = false;
        stopping.Session.Reopened += () => notified = true;
        for (var index = 0; index < 32; index++) stopping.Context.Reopened();
        stopping.Context.Stopping();
        var preparation = stopping.Context.PrepareStopAsync().AsTask();
        stopping.Pump.Until(preparation);
        preparation.GetAwaiter().GetResult();
        stopping.Context.Reopened();
        ExpandedTests.Check(!notified && stopping.Session.Failure is null,
            "Shutdown must cancel readiness and drain buffered native activations before teardown.");
    }

    private static void NativeFailure()
    {
        foreach (var cancellationFailure in new[] { false, true })
        {
            using var fixture = new NativeActivationFixture();
            fixture.Start();
            fixture.Pump.Until(fixture.StartupEntered.Task);
            var notified = 0;
            fixture.Session.Reopened += () =>
            {
                notified++;
                fixture.Session.BeginStopping();
                if (cancellationFailure) throw new OperationCanceledException("subscriber cancellation");
                throw new InvalidOperationException("activation subscriber failure");
            };
            fixture.Context.Reopened();
            fixture.Context.Reopened();
            fixture.ReleaseStartup();
            fixture.Pump.Until(() => notified == 1);
            fixture.Pump.Until(fixture.Context.ActivationCompletion);
            var preparation = fixture.Context.PrepareStopAsync().AsTask();
            fixture.Pump.Until(preparation);
            preparation.GetAwaiter().GetResult();
            ExpandedTests.Check(notified == 1 && (cancellationFailure
                    ? fixture.Session.Failure?.InnerException is OperationCanceledException
                    : fixture.Session.Failure?.Message == "activation subscriber failure"),
                "A subscriber exception cannot be mistaken for ordinary admission closure after the handler requests stop.");
        }
    }
    private sealed class ReadinessLifecycle : IDesktopLifecycle
    {
        internal Task? Wait { get; private set; }
        public ValueTask StartAsync(DesktopSession session, CancellationToken cancellationToken)
        {
            Wait = session.WaitForStartupAsync(cancellationToken);
            return ValueTask.CompletedTask;
        }
        public ValueTask StopAsync(DesktopSession session, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}

internal sealed class NativeActivationFixture : IDisposable
{
    private readonly TaskCompletionSource startupGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal UiTestPump Pump { get; } = new(drainBudget: 1);
    internal QueuedUiDispatcher Ui => Pump.Dispatcher;
    internal DesktopSession Session { get; }
    internal DesktopBackendContext Context { get; }
    internal TaskCompletionSource StartupEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal NativeActivationFixture()
    {
        Session = new(new DeferredBackend(), new(), new(), exitOnLastWindowClose: false);
        Context = new(Session, async _ => { StartupEntered.SetResult(); await startupGate.Task; });
    }
    internal void Start() => Context.Start(Ui, Fixture.Local);
    internal void ReleaseStartup() => startupGate.TrySetResult();

    public void Dispose()
    {
        var preparation = Context.PrepareStopAsync().AsTask();
        Pump.Until(preparation);
        preparation.GetAwaiter().GetResult();
        Context.Stopped();
        startupGate.TrySetResult();
    }
}
