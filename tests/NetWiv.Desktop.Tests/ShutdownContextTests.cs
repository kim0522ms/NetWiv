using System.Collections.Concurrent;
using System.Diagnostics;
using NetWiv.Desktop;

internal static class ShutdownContextTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("endpoint acknowledgement shutdown preserves cleanup admission through native synchronization context", AcknowledgeThenStop),
        ("application event delivery cannot inherit system cleanup admission", ApplicationEventAdmission),
        ("pending native state events stop before native owners are destroyed", PendingApplicationEvents)
    ];

    private static void ApplicationEventAdmission()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        var observed = 0;
        void Observe()
        {
            ExpandedTests.Check(!UiExecutionContext.IsSystem && UiExecutionContext.Current is null,
                "Application event subscribers cannot inherit framework cleanup or document authority.");
            ExpandedTests.Expect<InvalidOperationException>(() => fixture.Ui.Post(() =>
                throw new Exception("Ordinary application work was admitted after shutdown.")));
            observed++;
        }
        window.Changed += _ => Observe();
        using var subscription = window.Subscribe(_ => Observe());
        window.CloseRequestFailed += (_, _) => Observe();
        var host = fixture.Backend.Windows.Single();
        host.Callbacks.WindowChanged!(new(WindowEventKind.GeometryChanged, host.Snapshot));
        fixture.Ui.CloseAdmission();
        var close = window.RequestCloseAsync().AsTask();
        var cleanup = fixture.Ui.InvokeSystemAsync(() => 7).AsTask();
        fixture.Until(() => close.IsCompleted && cleanup.IsCompleted && observed == 3);
        ExpandedTests.Check(close.IsFaulted && cleanup.Result == 7 && fixture.Session.Failure is null,
            "User event work remains closed while explicit framework cleanup finishes.");
    }

    private static void PendingApplicationEvents()
    {
        using var fixture = new FeatureFixture();
        var window = fixture.Create("main");
        void Unexpected() => throw new Exception("Ordinary application events ran during shutdown.");
        window.Changed += _ => Unexpected();
        using var subscription = window.Subscribe(_ => Unexpected());
        var host = fixture.Backend.Windows.Single();
        host.Callbacks.WindowChanged!(new(WindowEventKind.GeometryChanged, host.Snapshot));
        fixture.Session.BeginStopping(); // Native owners remain live while lifecycle teardown is pending.
        host.Callbacks.WindowChanged!(new(WindowEventKind.ScaleChanged, host.Snapshot));
        var cleanup = fixture.Ui.InvokeSystemAsync(() => 7).AsTask();
        fixture.Until(() => cleanup.IsCompleted);
        ExpandedTests.Check(cleanup.Result == 7 && fixture.Session.Failure is null && !window.IsClosed,
            "Pending ordinary events must be skipped while native cleanup remains usable.");
    }

    private static void AcknowledgeThenStop()
    {
        for (var iteration = 0; iteration < 3; iteration++)
        {
            using var backend = new NativeContextBackend();
            var acknowledged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var builder = DesktopApplication.CreateBuilder(backend);
            builder.Endpoints.Add("ack", TestJsonContext.Default.String, TestJsonContext.Default.String, (string value, EndpointContext _, CancellationToken _) =>
            {
                acknowledged.TrySetResult(value); // The caller may stop before this endpoint's response settles.
                return ValueTask.FromResult(value);
            });
            builder.Permissions.AllowLocal("ack");
            using var application = builder.Build();
            application.Run(async session =>
            {
                await session.CreateWindowAsync(new());
                var receipt = await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5));
                ExpandedTests.Check(receipt == "received", "Native endpoint acknowledgement was lost.");
                await session.StopAsync();
            });
            ExpandedTests.Check(backend.Host?.CloseCount == 1 && backend.CleanupCallbacks == 1,
                "Normal stop must finish both native destruction and callbacks accepted during shutdown.");
        }
    }
}

internal sealed class NativeContextBackend : IDesktopBackend, IDisposable
{
    private readonly AutoResetEvent signal = new(false);
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> continuations = new();
    private QueuedUiDispatcher? dispatcher;
    private DesktopBackendContext? context;
    private bool requested;
    private bool stopping;
    private bool stopped;
    private bool lateCompletionQueued;
    internal NativeContextHost? Host { get; private set; }
    internal int CleanupCallbacks { get; private set; }
    public void Run(DesktopBackendContext value)
    {
        context = value;
        var previous = SynchronizationContext.Current;
        var nativeContext = new NativeContext(this);
        SynchronizationContext.SetSynchronizationContext(nativeContext);
        try
        {
            dispatcher = new(() => signal.Set());
            context.Start(dispatcher, Fixture.Local);
            var timeout = Stopwatch.StartNew();
            while (!stopped && timeout.Elapsed < TimeSpan.FromSeconds(10))
            {
                signal.WaitOne(10);
                using var nativeScope = UiExecutionContext.Suppress();
                if (requested && !stopping) _ = StopNativeAsync();
                dispatcher.Drain();
                if (context.IsStopping && !dispatcher.IsAdmissionOpen && !lateCompletionQueued)
                {
                    lateCompletionQueued = true;
                    nativeContext.Post(_ =>
                    {
                        using var callbackScope = UiExecutionContext.Suppress();
                        ExpandedTests.Check(!dispatcher.IsAdmissionOpen, "Late callback regression must run after ordinary admission closes.");
                        dispatcher.PostSystem(() => CleanupCallbacks++);
                    }, null);
                }
                for (var count = 0; count < 64 && continuations.TryDequeue(out var continuation); count++)
                    continuation.Callback(continuation.State);
            }
            ExpandedTests.Check(stopped, "Native synchronization-context shutdown fixture timed out.");
        }
        finally
        {
            dispatcher?.Stop();
            context.Stopped();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions options, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default)
    {
        Host = new NativeContextHost(dispatcher!, callbacks);
        SynchronizationContext.Current!.Post(_ => Host.Acknowledge(), null);
        return ValueTask.FromResult<IWindowHost>(Host);
    }
    public void RequestStop() { requested = true; signal.Set(); }
    private async Task StopNativeAsync()
    {
        stopping = true;
        await context!.PrepareStopAsync();
        await dispatcher!.InvokeSystemAsync(() =>
        {
            ExpandedTests.Check(CleanupCallbacks == 1, "Native owners cannot be destroyed before accepted cleanup callbacks finish.");
            stopped = true;
            dispatcher!.Stop();
            return true;
        });
    }
    public void Dispose() => signal.Dispose();
    private sealed class NativeContext(NativeContextBackend backend) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            backend.continuations.Enqueue((callback, state));
            backend.signal.Set();
        }
        public override void Send(SendOrPostCallback callback, object? state) => throw new NotSupportedException();
    }
}

internal sealed class NativeContextHost(QueuedUiDispatcher ui, WebViewCallbacks callbacks) : IWindowHost, IWebViewHost
{
    internal int CloseCount { get; private set; }
    public IWebViewHost WebView => this;
    internal void Acknowledge()
    {
        using var nativeScope = UiExecutionContext.Suppress();
        var activation = callbacks.CommitDocument(Fixture.Local, "native-context-document");
        callbacks.MessageReceived(new("{\"version\":1,\"type\":\"invoke\",\"id\":\"receipt\",\"endpoint\":\"ack\",\"args\":\"received\",\"epoch\":\""
            + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Fixture.Local, NativeFrameKind.MainFrame));
    }
    public async ValueTask CloseAsync() => await ui.InvokeAsync(() => { CloseCount++; callbacks.Closed(); return true; });
    public async ValueTask EvaluateDocumentAsync(string nonce, string script) => await ui.InvokeAsync(() => true);
    public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
    public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
}
