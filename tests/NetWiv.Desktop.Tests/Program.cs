using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;

if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("NETWIV_TEST_INSTALLER_EXIT") is { } exit)
{
    var recovery = args is ["/S", ..];
    File.AppendAllText(Environment.GetEnvironmentVariable("UPDATE_RESULT") + ".calls", recovery ? "R" : "I");
    Environment.ExitCode = recovery ? 0 : int.Parse(exit, System.Globalization.CultureInfo.InvariantCulture);
    return;
}

if (args is ["--print-bootstrap"] or ["--print-bootstrap-binary"])
{
    using var fixture = new Fixture();
    Console.WriteLine(fixture.Window.Callbacks.CommitDocument(Fixture.Local, "bootstrap-nonce",
        args[0] == "--print-bootstrap-binary" ? DocumentTransportFeatures.BinaryReplies : DocumentTransportFeatures.None).BootstrapScript);
    return;
}

var tests = new (string Name, Action Run)[]
{
    ("signed manual updates enforce identity, integrity and cancellation", UpdaterTests.Manual),
    ("automatic update retries and launches only after the event loop", UpdaterTests.Automatic),
    ("dispatcher queues on owner and preserves accepted cancellation semantics", DispatcherAdmission),
    ("script results require a live document and cancel before queued execution", ScriptAdmission),
    ("script results authenticate replies and retire pending evaluations on navigation", ScriptReplies),
    ("dispatcher bounds work and completes rejected work during shutdown", DispatcherShutdown),
    ("dispatcher contains wake and posted callback failures", DispatcherFaults),
    ("dispatcher concurrent producers cannot lose wakeups", DispatcherConcurrency),
    ("dispatcher modal reentrancy cannot run queued mutations recursively", DispatcherReentrancy),
    ("guest endpoints deny by default and exact origin denial wins", PermissionRules),
    ("buffered binary bodies enforce size, empty arguments and cancellation", BodyAdmission),
    ("forged capabilities, native sender mismatch and subframes are rejected", NativeAuthority),
    ("navigation before queued execution prevents stale endpoint side effects", StaleQueuedInvocation),
    ("navigation discards late results and cancels old document work", StaleCompletion),
    ("native invalidation cancels callbacks outside the native frame", CancellationCallbackBoundary),
    ("duplicate requests have one terminal owner and explicit cancellation", RequestOwnership),
    ("completion evaluation carries captured document nonce", CompletionGuard),
    ("main-thread pump starts asynchronously and closes exactly once", ApplicationLifecycle),
    ("user close is queued, vetoable and deferrable", CloseVetoAndDeferral),
    ("close deferral timeout vetoes and forced shutdown bypasses deferrals", CloseDeferralShutdown),
    ("closed callback cannot remove a replacement with the same window ID", WindowIdReuse),
    ("tray resident applications remain running after last window closes", ResidentApplication),
    ("saturated completion scheduling faults the session explicitly", SaturatedCompletion),
    ("early bridge invocation waits for native host attachment", EarlyBridgeInvocation),
    ("early invalidation retains close notification until host attachment", EarlyDocumentInvalidation),
    ("failed creation resolves concurrent shutdown", FailedCreationShutdown)
};
tests = tests.Concat(ExpandedTests.Cases).ToArray();
tests = tests.Concat(EndpointPolicyTests.Cases).ToArray();
tests = tests.Concat(ShutdownContextTests.Cases).ToArray();
tests = tests.Concat(InputTests.Cases).ToArray();
tests = tests.Concat(ActivationTests.Cases).ToArray();
tests = tests.Concat(SelectedViewTests.Cases).ToArray();
tests = tests.Concat(OwnershipTests.Cases).ToArray();
tests = tests.Concat(AllocationTests.Cases).ToArray();
tests = tests.Concat(ExecutionContextTests.Cases).ToArray();
tests = tests.Concat(BackendInvocationTests.Cases).ToArray();
tests = tests.Concat(Utf8DeliveryTests.Cases).ToArray();
tests = tests.Concat(RawBinaryDeliveryTests.Cases).ToArray();
foreach (var test in tests)
{
    test.Run();
    Console.WriteLine("PASS " + test.Name);
}
Console.WriteLine($"PASS {tests.Length} desktop core checks");

static void ScriptAdmission()
{
    using var f = new Fixture();
    var view = f.Window.WebView;
    using (UiExecutionContext.Constrain(() => true, CancellationToken.None))
        Throws<InvalidOperationException>(() => view.EvaluateScriptAsync("1").GetAwaiter().GetResult());
    using var caller = new CancellationTokenSource();
    var queued = view.EvaluateScriptAsync("1", caller.Token);
    caller.Cancel();
    f.Until(() => queued.IsCompleted);
    var early = view.EvaluateScriptAsync("2", caller.Token);
    f.Dispatcher.Drain();
    Check(queued.IsCanceled && early.IsCanceled && f.Host.Evaluations.Count == 0, "Canceled evaluation reached the engine.");
    f.Window.Invalidate();
    Throws<InvalidOperationException>(() => view.EvaluateScriptAsync("3").GetAwaiter().GetResult());
}

static void ScriptReplies()
{
    using var f = new Fixture();
    var view = f.Window.WebView;
    var first = view.EvaluateScriptAsync("40+2");
    f.Until(() => f.Host.Evaluations.Count == 1);
    var script = f.Host.Evaluations.Single();
    var id = script.Split("const id = \"", StringSplitOptions.None)[1].Split('"')[0];
    var activation = f.Activation;
    void Reply(string token, NativeFrameKind frame, Uri source, int value = 0)
    {
        var json = $$"""{"version":1,"type":"script-result","id":"{{id}}","epoch":"{{activation.Epoch}}","capability":"{{token}}","json":"{{value}}"}""";
        f.Window.Callbacks.MessageReceived(new(json, source, frame));
    }
    Reply("wrong", NativeFrameKind.MainFrame, Fixture.Local);
    Reply(activation.Capability, NativeFrameKind.Subframe, Fixture.Local);
    Reply(activation.Capability, NativeFrameKind.MainFrame, new Uri("https://foreign.invalid/"));
    Check(!first.IsCompleted, "A foreign message completed a script evaluation.");
    Reply(activation.Capability, NativeFrameKind.MainFrame, Fixture.Local, 42);
    f.Until(() => first.IsCompleted);
    Check(first.GetAwaiter().GetResult().GetInt32() == 42, "Lost script result.");
    var pending = Enumerable.Range(0, 64).Select(_ => view.EvaluateScriptAsync("0")).ToArray();
    Throws<InvalidOperationException>(() => view.EvaluateScriptAsync("0").GetAwaiter().GetResult());
    f.Activate(Fixture.Local);
    f.Until(() => pending.All(task => task.IsCompleted));
    Check(pending.All(task => task.IsCanceled), "A replacement document retained a script evaluation.");
    Check(!f.Host.Evaluations.Any(code => code.Contains("const id =") && code != script), "Stale code ran in the replacement document.");
}

static void DispatcherAdmission()
{
    var wakes = 0;
    var dispatcher = new QueuedUiDispatcher(() => wakes++);
    var ran = false;
    dispatcher.Post(() => ran = true);
    Check(!ran && wakes == 1, "Post must always queue.");
    using var cancellation = new CancellationTokenSource();
    var accepted = dispatcher.InvokeAsync(() => 42, cancellation.Token).AsTask();
    cancellation.Cancel();
    Throws<OperationCanceledException>(() => dispatcher.InvokeAsync(() => 1, cancellation.Token));
    dispatcher.Drain();
    Check(ran && accepted.Result == 42, "Accepted mutation must return its actual result.");
}

static void DispatcherShutdown()
{
    var dispatcher = new QueuedUiDispatcher(() => { }, capacity: 2, drainBudget: 1);
    var first = dispatcher.InvokeAsync(() => 1).AsTask();
    var second = dispatcher.InvokeAsync(() => 2).AsTask();
    Throws<InvalidOperationException>(() => dispatcher.Post(() => { }));
    dispatcher.Drain();
    Check(first.Result == 1 && !second.IsCompleted, "A drain must respect its budget.");
    dispatcher.Stop();
    Check(second.IsFaulted, "Queued requests must be terminal after shutdown.");
    Throws<InvalidOperationException>(() => dispatcher.Post(() => { }));
}

static void DispatcherFaults()
{
    var dispatcher = new QueuedUiDispatcher(() => throw new IOException("wake failed"));
    var failureCount = 0;
    dispatcher.Faulted += _ => failureCount++;
    var task = dispatcher.InvokeAsync(() => 1).AsTask();
    Check(task.IsFaulted && failureCount == 1, "Wake failure must fail accepted work.");
    var callbacks = new QueuedUiDispatcher(() => { });
    callbacks.Post(() => throw new InvalidOperationException("callback failed"));
    var pending = callbacks.InvokeAsync(() => 1).AsTask();
    callbacks.Drain();
    Check(pending.IsFaulted, "Posted callback failure must stop queued work.");
}

static void DispatcherConcurrency()
{
    using var signal = new AutoResetEvent(false);
    var dispatcher = new QueuedUiDispatcher(() => signal.Set(), capacity: 8192, drainBudget: 7);
    var total = 0;
    var producers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
    {
        for (var count = 0; count < 200; count++)
            await dispatcher.InvokeAsync(() => Interlocked.Increment(ref total));
    })).ToArray();
    var all = Task.WhenAll(producers);
    var timeout = Stopwatch.StartNew();
    while (!all.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(10))
    {
        if (signal.WaitOne(1000)) dispatcher.Drain();
    }
    Check(all.IsCompleted, "Work was stranded without a wake.");
    all.GetAwaiter().GetResult();
    Check(total == 1600, "Concurrent producer work was lost or duplicated.");
}

static void DispatcherReentrancy()
{
    var dispatcher = new QueuedUiDispatcher(() => { });
    var sequence = new List<string>();
    dispatcher.Post(() =>
    {
        sequence.Add("outer-start");
        dispatcher.Post(() => sequence.Add("inner"));
        dispatcher.Drain();
        sequence.Add("outer-end");
    });
    dispatcher.Drain();
    Check(sequence.SequenceEqual(["outer-start", "outer-end", "inner"]), "A nested native loop cannot drain inside an executing operation.");
}

static void BodyAdmission()
{
    var registry = new EndpointRegistry();
    var calls = 0;
    registry.AddBody("body", TestJsonContext.Default.String, (bytes, _, _) =>
    {
        calls++;
        return ValueTask.FromResult(bytes.Length.ToString());
    });
    Check(registry.TryGet("body", out var endpoint), "Missing body registration.");
    void Send(int size, string json = "{}", CancellationToken token = default)
    {
        using var document = JsonDocument.Parse(json);
        using var stream = new MemoryStream(new byte[size]);
        using var response = endpoint.Upload!(document.RootElement, stream,
            new EndpointContext("main", Fixture.Local, "epoch"), token).AsTask().GetAwaiter().GetResult();
        Check(stream.CanRead, "Body reader closed the caller stream.");
    }
    Send(0);
    Send(1024 * 1024);
    ExpandedTests.Expect<PayloadTooLargeException>(() => Send(1024 * 1024 + 1));
    ExpandedTests.Expect<JsonException>(() => Send(1, "{\"unexpected\":true}"));
    ExpandedTests.Expect<OperationCanceledException>(() => Send(1, token: new CancellationToken(true)));
    Check(calls == 2, "An unapproved body reached the command.");
}

static void PermissionRules()
{
    using var denied = new Fixture();
    denied.Send("a");
    denied.Until(() => denied.Host.Scripts.Count != 0);
    Check(denied.Calls == 0 && denied.Host.Scripts.Single().Contains("permission_denied"), "Unspecified permission must deny.");
    using var allowed = new Fixture(permission => permission.AllowLocal("echo"));
    allowed.Send("b");
    allowed.Until(() => allowed.Host.Scripts.Count != 0);
    Check(allowed.Calls == 1, "Explicit local grant must allow.");
    allowed.Activate(new Uri("https://example.invalid/"));
    allowed.Send("c");
    allowed.Until(() => allowed.Host.Scripts.Count == 2);
    Check(allowed.Calls == 1 && allowed.Host.Scripts.Last().Contains("permission_denied"), "Local grant must not cover remote documents.");
    using var precedence = new Fixture(permission => { permission.AllowLocal("echo"); permission.DenyLocal("echo"); });
    precedence.Send("d");
    precedence.Until(() => precedence.Host.Scripts.Count != 0);
    Check(precedence.Calls == 0, "Explicit denial must win.");
    var policy = new EndpointPermissions();
    policy.AllowOrigin("x", new Uri("https://example.invalid:444/"));
    Check(!policy.Allows("x", new Uri("https://example.invalid/"), Fixture.Local), "Ports are part of an origin.");
    Throws<ArgumentException>(() => policy.AllowOrigin("x", new Uri("https://user@example.invalid/")));
}

static void NativeAuthority()
{
    using var fixture = new Fixture(permission => permission.AllowLocal("echo"));
    fixture.Send("forged", capability: "forged");
    fixture.Send("frame", frame: NativeFrameKind.Subframe);
    fixture.Send("source", source: new Uri("https://example.invalid/"));
    fixture.Dispatcher.Drain();
    Check(fixture.Calls == 0 && fixture.Host.Scripts.Count == 0, "Native identity and capability must both authenticate.");
    fixture.Send("gtk", frame: NativeFrameKind.Unavailable, source: null);
    fixture.Until(() => fixture.Host.Scripts.Count != 0);
    Check(fixture.Calls == 1, "GTK requires the document capability when native frame metadata is unavailable.");
}

static void StaleQueuedInvocation()
{
    using var fixture = new Fixture(permission => permission.AllowLocal("echo"));
    fixture.Send("old");
    fixture.Activate(Fixture.Local);
    fixture.Dispatcher.Drain();
    Check(fixture.Calls == 0 && fixture.Host.Scripts.Count == 0, "A revoked queued invocation must never enter the endpoint.");
}

static void StaleCompletion()
{
    var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken token = default;
    using var fixture = new Fixture(permission => permission.AllowLocal("echo"), (_, _, cancellation) =>
    {
        token = cancellation;
        return new(response.Task);
    });
    fixture.Send("old");
    fixture.Dispatcher.Drain();
    Check(fixture.Calls == 1, "The endpoint must be executing.");
    fixture.Activate(new Uri("https://example.invalid/"));
    Check(token.IsCancellationRequested, "Navigation must cancel document work.");
    response.SetResult("secret-old-result");
    fixture.PumpFor(TimeSpan.FromMilliseconds(30));
    Check(fixture.Host.Scripts.Count == 0, "An old document must never deliver into a replacement document.");
}

static void CancellationCallbackBoundary()
{
    var callback = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var fixture = new Fixture(permission => permission.AllowLocal("echo"), (_, _, cancellation) =>
    {
        cancellation.Register(() => callback.TrySetResult(Environment.CurrentManagedThreadId));
        return new(response.Task);
    });
    fixture.Send("cancel-boundary");
    fixture.Dispatcher.Drain();
    var nativeThread = Environment.CurrentManagedThreadId;
    fixture.Window.Callbacks.InvalidateDocument();
    fixture.Until(() => callback.Task.IsCompleted);
    Check(callback.Task.Result != nativeThread, "User cancellation callbacks cannot execute inside the native callback frame.");
    fixture.Until(() => fixture.Host.Evaluations.Any(script => script.Contains("type:'closed'", StringComparison.Ordinal)));
    response.SetResult("late");
}

static void RequestOwnership()
{
    var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var fixture = new Fixture(permission => permission.AllowLocal("echo"), (_, _, _) => new(response.Task));
    fixture.Send("duplicate");
    fixture.Send("duplicate");
    fixture.Dispatcher.Drain();
    Check(fixture.Calls == 1, "A duplicate pending ID cannot execute twice.");
    response.SetResult("done");
    fixture.Until(() => fixture.Host.Scripts.Count != 0);
    Check(fixture.Host.Scripts.Count == 1, "A request has exactly one terminal response.");
    using var cancelled = new Fixture(permission => permission.AllowLocal("echo"));
    cancelled.Send("cancelled");
    cancelled.Send("cancelled", type: "cancel");
    cancelled.Until(() => cancelled.Host.Scripts.Count != 0);
    Check(cancelled.Calls == 0 && cancelled.Host.Scripts.Single().Contains("cancelled"), "Cancellation before execution must skip the handler and terminate.");
}

static void CompletionGuard()
{
    using var fixture = new Fixture(permission => permission.AllowLocal("echo"));
    fixture.Send("guard");
    fixture.Until(() => fixture.Host.Scripts.Count != 0);
    Check(fixture.Host.Scripts.Single().StartsWith("if(this.__NETWIV_DOCUMENT_NONCE__===\"nonce-1\")", StringComparison.Ordinal),
        "The actual evaluated script must carry the old unpredictable document nonce.");
    Check(fixture.Activation.BootstrapScript.Contains("__NETWIV_DOCUMENT_NONCE__!==\"nonce-1\"", StringComparison.Ordinal),
        "Late activation must refuse a replacement document.");
    Check(!fixture.Activation.BootstrapScript.Contains("epoch,capability,assetBase", StringComparison.Ordinal), "Capability must remain in a closure.");
}

static void ApplicationLifecycle()
{
    using var backend = new PumpBackend();
    var builder = DesktopApplication.CreateBuilder(backend);
    using var application = builder.Build();
    DesktopSession? ran = null;
    application.Run(async session =>
    {
        ran = session;
        var window = await session.CreateWindowAsync(new WindowOptions());
        await window.SetTitleAsync("ready");
        await window.CloseAsync();
        await window.CloseAsync();
    });
    Check(ran?.State == DesktopSessionState.Stopped && backend.Host.CloseCount == 1 && backend.Host.Title == "ready", "Pump lifecycle must complete owned cleanup once.");
    Throws<InvalidOperationException>(() => application.Run(_ => ValueTask.CompletedTask));
}

static void FailedCreationShutdown()
{
    var backend = new DeferredBackend();
    var endpoints = new EndpointRegistry();
    var session = new DesktopSession(backend, endpoints, new());
    var dispatcher = new QueuedUiDispatcher(() => { });
    session.Start(dispatcher, Fixture.Local);
    var creation = session.CreateWindowAsync(new WindowOptions()).AsTask();
    dispatcher.Drain();
    var stop = session.StopAsync().AsTask();
    backend.Creation.SetException(new InvalidOperationException("creation failed"));
    PumpUntil(dispatcher, () => creation.IsCompleted && stop.IsCompleted);
    Check(creation.IsFaulted && stop.IsCompletedSuccessfully && backend.Stops == 1, "Failed creation must unblock accepted shutdown.");
    session.End();
}

static void CloseVetoAndDeferral()
{
    using var veto = new Fixture();
    var events = 0;
    veto.Window.Closing += (_, request) => { events++; request.Cancel = true; };
    veto.Window.Callbacks.CloseRequested!();
    Check(events == 0, "Native user close must not run user handlers in the callback frame.");
    veto.Until(() => events == 1);
    veto.PumpFor(TimeSpan.FromMilliseconds(10));
    Check(veto.Host.CloseCount == 0, "Veto must preserve the native window.");

    using var deferred = new Fixture();
    WindowCloseDeferral? deferral = null;
    WindowClosingEventArgs? args = null;
    deferred.Window.Closing += (_, request) => { args = request; deferral = request.GetDeferral(); };
    var first = deferred.Window.RequestCloseAsync().AsTask();
    var second = deferred.Window.RequestCloseAsync().AsTask();
    deferred.Until(() => deferral is not null);
    Check(ReferenceEquals(first, second) && !first.IsCompleted && deferred.Host.CloseCount == 0, "Repeated user close must share the pending decision.");
    Throws<InvalidOperationException>(() => args!.GetDeferral());
    deferral!.Complete();
    deferral.Complete();
    deferred.Until(() => first.IsCompleted);
    Check(first.Result && deferred.Host.CloseCount == 1, "Approved deferral closes exactly once.");
}

static void CloseDeferralShutdown()
{
    using var timeout = new Fixture(closeTimeout: TimeSpan.FromMilliseconds(20));
    WindowCloseDeferral? pending = null;
    timeout.Window.Closing += (_, request) => pending = request.GetDeferral();
    var request = timeout.Window.RequestCloseAsync().AsTask();
    timeout.Until(() => request.IsCompleted);
    Check(request.IsFaulted && request.Exception!.InnerException is TimeoutException
        && timeout.Window.LastCloseRequestFailure is TimeoutException && timeout.Host.CloseCount == 0,
        "Expired deferral must veto with an observable error.");
    pending!.Complete();

    using var forced = new Fixture();
    WindowCloseDeferral? outstanding = null;
    forced.Window.Closing += (_, args) => outstanding = args.GetDeferral();
    var waiting = forced.Window.RequestCloseAsync().AsTask();
    forced.Until(() => outstanding is not null);
    var close = forced.Window.CloseAsync().AsTask();
    forced.Until(() => waiting.IsCompleted && close.IsCompleted);
    Check(waiting.Result && forced.Host.CloseCount == 1, "Forced close must bypass pending user deferrals.");
    outstanding!.Complete();
}

static void WindowIdReuse()
{
    var backend = new ReuseBackend();
    var session = new DesktopSession(backend, new(), new(), exitOnLastWindowClose: false);
    var dispatcher = new QueuedUiDispatcher(() => { });
    session.Start(dispatcher, Fixture.Local);
    var first = session.CreateWindowAsync(new WindowOptions { Id = "same" }).AsTask();
    PumpUntil(dispatcher, () => first.IsCompleted);
    var oldHost = backend.Hosts.Single();
    var close = first.Result.CloseAsync().AsTask();
    PumpUntil(dispatcher, () => oldHost.CloseCount == 1);
    var replacement = session.CreateWindowAsync(new WindowOptions { Id = "same" }).AsTask();
    PumpUntil(dispatcher, () => replacement.IsCompleted);
    oldHost.CloseCompletion.SetResult();
    PumpUntil(dispatcher, () => close.IsCompleted);
    var duplicate = session.CreateWindowAsync(new WindowOptions { Id = "same" }).AsTask();
    Check(duplicate.IsFaulted, "A late old closed notification must not remove the replacement registration.");
    session.End();
}

static void ResidentApplication()
{
    var backend = new ReuseBackend();
    var session = new DesktopSession(backend, new(), new(), exitOnLastWindowClose: false);
    var dispatcher = new QueuedUiDispatcher(() => { });
    session.Start(dispatcher, Fixture.Local);
    var created = session.CreateWindowAsync(new WindowOptions()).AsTask();
    PumpUntil(dispatcher, () => created.IsCompleted);
    var close = created.Result.CloseAsync().AsTask();
    PumpUntil(dispatcher, () => backend.Hosts[0].CloseCount == 1);
    backend.Hosts[0].CloseCompletion.SetResult();
    PumpUntil(dispatcher, () => close.IsCompleted);
    Check(session.State == DesktopSessionState.Running && backend.Stops == 0, "Resident app must retain its event loop.");
    var stop = session.StopAsync().AsTask();
    PumpUntil(dispatcher, () => stop.IsCompleted);
    Check(backend.Stops == 1, "Explicit resident app stop must terminate the backend.");
    session.End();
}

static void SaturatedCompletion()
{
    using var fixture = new Fixture(permission => permission.AllowLocal("echo"), capacity: 1);
    fixture.Dispatcher.Post(() => { });
    fixture.Send("overflow");
    fixture.Until(() => fixture.Session.Failure is not null);
    Check(fixture.Calls == 0, "An accepted request that cannot execute must fault instead of hanging invisibly.");
}

static void EarlyBridgeInvocation() => RunEarlyBridgeScenario(invalidate: false);
static void EarlyDocumentInvalidation() => RunEarlyBridgeScenario(invalidate: true);

static void RunEarlyBridgeScenario(bool invalidate)
{
    var backend = new EarlyMessageBackend(invalidate);
    var endpoints = new EndpointRegistry();
    var calls = 0;
    endpoints.Add("echo", TestJsonContext.Default.String, TestJsonContext.Default.String,
        (string value, EndpointContext _, CancellationToken _) =>
        {
            calls++;
            return ValueTask.FromResult(value);
        });
    var permissions = new EndpointPermissions();
    permissions.AllowLocal("echo");
    var session = new DesktopSession(backend, endpoints, permissions, exitOnLastWindowClose: false);
    var dispatcher = new QueuedUiDispatcher(() => { });
    session.Start(dispatcher, Fixture.Local);
    var creation = session.CreateWindowAsync(new WindowOptions()).AsTask();
    dispatcher.Drain();
    Check(!creation.IsCompleted && backend.Host.Evaluations.Count == 0 && session.Failure is null,
        "Bridge callbacks may precede host attachment without failing or touching an unavailable host.");
    Check(calls == (invalidate ? 0 : 1), "Early invocation must obey queued document invalidation.");
    backend.Creation.SetResult(backend.Host);
    PumpUntil(dispatcher, () => creation.IsCompleted && backend.Host.Evaluations.Count != 0);
    Check(session.Failure is null, "Host attachment must release the waiting response without a session fault.");
    if (invalidate)
        Check(backend.Host.Evaluations.Single().Contains("type:'closed'", StringComparison.Ordinal),
            "Pre-attachment invalidation must deliver the captured document's close notification.");
    else
        Check(backend.Host.Scripts.Single().Contains("\"id\":\"early\"", StringComparison.Ordinal),
            "The early request must receive its result after attachment.");
    session.End();
}

static void PumpUntil(QueuedUiDispatcher dispatcher, Func<bool> done)
{
    var timeout = Stopwatch.StartNew();
    while (!done() && timeout.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(1); }
    Check(done(), "Timed out waiting for the runtime operation.");
}
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}

sealed class Fixture : IDisposable
{
    public static readonly Uri Local = new("https://netwiv.localhost/");
    public QueuedUiDispatcher Dispatcher { get; }
    public FakeHost Host { get; } = new();
    public DesktopWindow Window { get; }
    public DocumentActivation Activation { get; private set; } = null!;
    public int Calls { get; private set; }
    private readonly DesktopSession session;
    public DesktopSession Session => session;
    private Uri source = Local;
    private int nonce;
    public Fixture(Action<EndpointPermissions>? configure = null,
        Func<string, EndpointContext, CancellationToken, ValueTask<string>>? handler = null,
        TimeSpan? closeTimeout = null, int capacity = 1024)
    {
        Dispatcher = new(() => { }, capacity);
        var registry = new EndpointRegistry();
        registry.Add("echo", TestJsonContext.Default.String, TestJsonContext.Default.String, (string args, EndpointContext context, CancellationToken cancellation) =>
        {
            Calls++;
            return handler?.Invoke(args, context, cancellation) ?? ValueTask.FromResult(args);
        });
        var permissions = new EndpointPermissions();
        configure?.Invoke(permissions);
        session = new DesktopSession(new DeferredBackend(), registry, permissions);
        session.Start(Dispatcher, Local);
        Window = new DesktopWindow(session, "main", registry, permissions, closeTimeout);
        Window.Attach(Host);
        Activate(Local);
    }
    public void Activate(Uri uri)
    {
        source = uri;
        Activation = Window.Callbacks.CommitDocument(uri, "nonce-" + ++nonce);
    }
    public void Send(string id, string type = "invoke", string? capability = null,
        NativeFrameKind frame = NativeFrameKind.MainFrame, Uri? source = null)
    {
        var json = "{\"version\":1,\"type\":\"" + type + "\",\"id\":\"" + id
            + "\",\"endpoint\":\"echo\",\"args\":\"value\",\"epoch\":\"" + Activation.Epoch
            + "\",\"capability\":\"" + (capability ?? Activation.Capability) + "\"}";
        Window.Callbacks.MessageReceived(new(json, frame == NativeFrameKind.Unavailable ? source : source ?? this.source, frame));
    }
    public void Until(Func<bool> done)
    {
        var timeout = Stopwatch.StartNew();
        while (!done() && timeout.Elapsed < TimeSpan.FromSeconds(5)) { Dispatcher.Drain(); Thread.Sleep(1); }
        if (!done()) throw new Exception("Fixture timed out.");
    }
    public void PumpFor(TimeSpan duration)
    {
        var time = Stopwatch.StartNew();
        while (time.Elapsed < duration) { Dispatcher.Drain(); Thread.Sleep(1); }
    }
    public void Dispose() { Window.Invalidate(); session.End(); }
}

sealed class FakeHost : IWindowHost, IWebViewHost
{
    public List<string> Scripts { get; } = [];
    public List<string> Evaluations { get; } = [];
    public int CloseCount { get; private set; }
    public string? Title { get; private set; }
    public IWebViewHost WebView => this;
    public ValueTask CloseAsync() { CloseCount++; return ValueTask.CompletedTask; }
    public ValueTask EvaluateAsync(string script)
    {
        Evaluations.Add(script);
        if (script.Contains("\"type\":\"result\"", StringComparison.Ordinal)) Scripts.Add(script);
        return ValueTask.CompletedTask;
    }
    public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script) => EvaluateAsync(script);
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask SetTitleAsync(string title) { Title = title; return ValueTask.CompletedTask; }
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
}

sealed class DeferredBackend : IDesktopBackend
{
    public TaskCompletionSource<IWindowHost> Creation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Stops { get; private set; }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default) => new(Creation.Task);
    public void RequestStop() => Stops++;
    public void Run(DesktopBackendContext context) => throw new NotSupportedException();
}

sealed class PumpBackend : IDesktopBackend, IDisposable
{
    private readonly AutoResetEvent signal = new(false);
    private bool stop;
    public FakeHost Host { get; } = new();
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default) => ValueTask.FromResult<IWindowHost>(Host);
    public void RequestStop() { stop = true; signal.Set(); }
    public void Run(DesktopBackendContext context)
    {
        var dispatcher = new QueuedUiDispatcher(() => signal.Set());
        context.Start(dispatcher, Fixture.Local);
        var timeout = Stopwatch.StartNew();
        while (!stop && timeout.Elapsed < TimeSpan.FromSeconds(5)) { signal.WaitOne(100); dispatcher.Drain(); }
        if (!stop) throw new Exception("Pump did not stop.");
        context.Stopping();
        dispatcher.Stop();
        context.Stopped();
    }
    public void Dispose() => signal.Dispose();
}

sealed class ReuseBackend : IDesktopBackend
{
    public List<DelayedCloseHost> Hosts { get; } = [];
    public int Stops { get; private set; }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default)
    {
        var host = new DelayedCloseHost(callbacks);
        Hosts.Add(host);
        return ValueTask.FromResult<IWindowHost>(host);
    }
    public void RequestStop() => Stops++;
    public void Run(DesktopBackendContext context) => throw new NotSupportedException();
}

sealed class EarlyMessageBackend(bool invalidate) : IDesktopBackend
{
    public TaskCompletionSource<IWindowHost> Creation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public FakeHost Host { get; } = new();
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks,
        CancellationToken beforeAdmission = default)
    {
        var activation = callbacks.CommitDocument(Fixture.Local, "early-document-nonce");
        callbacks.MessageReceived(new("{\"version\":1,\"type\":\"invoke\",\"id\":\"early\",\"endpoint\":\"echo\",\"args\":\"value\",\"epoch\":\""
            + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Fixture.Local, NativeFrameKind.MainFrame));
        if (invalidate) callbacks.InvalidateDocument();
        return new(Creation.Task);
    }
    public void RequestStop() { }
    public void Run(DesktopBackendContext context) => throw new NotSupportedException();
}

sealed class DelayedCloseHost(WebViewCallbacks callbacks) : IWindowHost, IWebViewHost
{
    public TaskCompletionSource CloseCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int CloseCount { get; private set; }
    public IWebViewHost WebView => this;
    public ValueTask CloseAsync() { CloseCount++; callbacks.Closed(); return new(CloseCompletion.Task); }
    public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
    public ValueTask EvaluateDocumentAsync(string nonce, string script) => ValueTask.CompletedTask;
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
}

[JsonSerializable(typeof(string))]
internal partial class TestJsonContext : JsonSerializerContext;
