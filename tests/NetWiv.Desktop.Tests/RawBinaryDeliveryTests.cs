using System.Collections.Concurrent;
using System.Diagnostics;
using NetWiv.Desktop;

internal static class RawBinaryDeliveryTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("raw binary borrow preserves exact identity bytes and receipt lifetime before fallback", RawBorrow),
        ("raw stream cancellation waits for native quiescence without failing the active session", RequestCancellation),
        ("cancelled raw slot admission preserves independent view progress", SlotCancellation),
        ("cancelled document budget waits preserve per-stream capacity", BudgetCancellation),
        ("binary receiver activation binds lexical receiver before readiness without native attachment", ActivationBinding)
    ];

    private static void RawBorrow()
    {
        using var request = new CancellationTokenSource();
        using var document = new CancellationTokenSource();
        var host = new RawHost();
        const string identity = "id\0\"\\한😀";
        var bytes = new byte[49152]; new Random(651).NextBytes(bytes);
        using var delivery = new BinaryDeliveryBuffer("not a script or JSON", "nonce", document.Token, "epoch", identity, request.Token, binaryBytes: true);
        var operation = delivery.DeliverAsync(host, long.MaxValue, bytes).AsTask();
        var pending = host.Received.Single();
        Check(pending.Chunk.DocumentEpoch == "epoch" && pending.Chunk.DocumentNonce == "nonce"
            && pending.Chunk.RequestId == identity && pending.Chunk.Sequence == long.MaxValue && pending.Chunk.BinaryBytes
            && pending.Chunk.RequestCancellation == request.Token && pending.Chunk.Bytes.Span.SequenceEqual(bytes),
            "Raw delivery must carry exact typed metadata without parsing/encoding a script prefix.");
        pending.Chunk.ValidateTarget(host);
        Expect<ArgumentException>(() => pending.Chunk.ValidateTarget(new RawHost()));
        Check(!operation.IsCompleted && host.Utf8Calls == 0 && host.Controls.Count == 0,
            "A raw-capable host must be selected before UTF8/string conversion and await receipt.");
        document.Cancel();
        Check(!operation.IsCompleted && pending.Chunk.Bytes.Span.SequenceEqual(bytes),
            "Document revocation cannot expire a borrow still in native use.");
        pending.Terminal.SetResult(); operation.GetAwaiter().GetResult();
        Expect<ObjectDisposedException>(() => _ = pending.Chunk.Bytes);
        Expect<ObjectDisposedException>(() => pending.Chunk.ValidateTarget(host));
        Check(bytes.Any(value => value != 0), "The stream producer retains ownership of its existing read buffer.");
        using var failure = new BinaryDeliveryBuffer("unused", "nonce", default, "epoch", "failure");
        Expect<ArgumentOutOfRangeException>(() => failure.DeliverAsync(host, 0, new byte[49153]).GetAwaiter().GetResult());
        Expect<ArgumentOutOfRangeException>(() => failure.DeliverAsync(host, -1, new byte[] { 1 }).GetAwaiter().GetResult());
        var failed = failure.DeliverAsync(host, 0, new byte[] { 1 }).AsTask();
        var failing = host.Received.Single(item => item.Chunk.RequestId == "failure");
        failing.Terminal.SetException(new InvalidOperationException("native fault"));
        Expect<InvalidOperationException>(() => failed.GetAwaiter().GetResult());
        Expect<ObjectDisposedException>(() => _ = failing.Chunk.Bytes);
        Check(host.Utf8Calls == 0 && host.Controls.Count == 0, "A possibly published raw failure must never be retried through another transport.");
    }

    private static void RequestCancellation()
    {
        foreach (var child in new[] { false, true })
        {
            using var fixture = new RawFixture(child);
            fixture.Send("cancel-me", binaryBytes: child); fixture.Until(() => fixture.Host.Received.Count == 1);
            var pending = fixture.Host.Received.Single();
            Check(pending.Chunk.DocumentEpoch == fixture.Activation.Epoch && pending.Chunk.RequestId == "cancel-me",
                "Main and child native frames must bind their own admitted document identity.");
            fixture.Send("cancel-me", "cancel"); fixture.Until(() => pending.CancelObserved.Task.IsCompleted);
            Check(pending.Chunk.Bytes.Length == 49152 && pending.Chunk.Bytes.Span[0] == 53 && pending.Chunk.BinaryBytes == child
                && fixture.Host.Controls.Count == 0
                && fixture.Session.State == DesktopSessionState.Running, "Cancellation must not complete delivery or send a terminal before native quiescence.");
            pending.Terminal.SetCanceled(pending.Chunk.RequestCancellation);
            fixture.Until(() => fixture.Host.Controls.Any(script => script.Contains("\"code\":\"cancelled\"", StringComparison.Ordinal)));
            Expect<ObjectDisposedException>(() => _ = pending.Chunk.Bytes);
            Check(fixture.Body.Disposed && fixture.Session.Failure is null && fixture.Session.State == DesktopSessionState.Running,
                "An explicitly cancelled current-document stream must dispose its producer without failing the application.");
            Check(fixture.Host.Utf8Calls == 0, "Cancellation after possible raw publication must never retry through UTF8.");
        }
    }

    private static void BudgetCancellation()
    {
        using var budget = new SemaphoreSlim(0, 1);
        using var credit = new StreamCredit(1, budget);
        using var cancellation = new CancellationTokenSource();
        var pending = credit.TakeAsync(cancellation.Token).AsTask();
        Check(!pending.IsCompleted, "The shared document budget must gate production.");
        cancellation.Cancel();
        Expect<OperationCanceledException>(() => pending.GetAwaiter().GetResult());
        budget.Release();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        credit.TakeAsync(timeout.Token).GetAwaiter().GetResult();
        Check(credit.Produced() == 0 && credit.Acknowledge(0) && budget.CurrentCount == 1,
            "A cancelled wait cannot consume stream capacity, sequence or shared budget.");
        credit.Revoke();
        Check(budget.CurrentCount == 1 && !credit.Acknowledge(0), "Revocation cannot release an acknowledged item twice.");
    }

    private static void SlotCancellation()
    {
        var host = new RawHost();
        using var first = Buffer("first"); using var second = Buffer("second");
        using var cancellation = new CancellationTokenSource();
        using var waiting = Buffer("waiting", cancellation.Token);
        var firstTask = first.DeliverAsync(host, 0, new byte[] { 1 }).AsTask();
        var secondTask = second.DeliverAsync(host, 0, new byte[] { 2 }).AsTask();
        var waitingTask = waiting.DeliverAsync(host, 0, new byte[] { 3 }).AsTask();
        Check(host.Received.Count == 2 && host.Entered.Count == 3 && !waitingTask.IsCompleted, "Native capacity must be independent of producer credits.");
        var waitingChunk = host.Entered.Single(chunk => chunk.RequestId == "waiting");
        cancellation.Cancel();
        Expect<OperationCanceledException>(() => waitingTask.GetAwaiter().GetResult());
        Expect<ObjectDisposedException>(() => _ = waitingChunk.Bytes);
        Check(host.Received.Count == 2 && !firstTask.IsCompleted && !secondTask.IsCompleted,
            "Cancelling one slot waiter cannot acknowledge or cancel unrelated streams.");
        var otherView = new RawHost();
        using var independent = Buffer("independent");
        var independentTask = independent.DeliverAsync(otherView, 0, new byte[] { 4 }).AsTask();
        otherView.Received.Single().Terminal.SetResult(); independentTask.GetAwaiter().GetResult();
        Check(!firstTask.IsCompleted && !secondTask.IsCompleted, "A paused view must not consume another view's transport capacity.");
        foreach (var pending in host.Received) pending.Terminal.SetResult();
        Task.WhenAll(firstTask, secondTask).GetAwaiter().GetResult();
        static BinaryDeliveryBuffer Buffer(string id, CancellationToken token = default) => new("unused", "nonce", default, "epoch", id, token);
    }

    private static void ActivationBinding()
    {
        var dispatcher = new QueuedUiDispatcher(() => { });
        var registry = new EndpointRegistry(); var permissions = new EndpointPermissions();
        var session = new DesktopSession(new DeferredBackend(), registry, permissions);
        session.Start(dispatcher, Fixture.Local);
        try
        {
            var window = new DesktopWindow(session, "early", registry, permissions);
            var normal = window.Callbacks.CommitDocument(Fixture.Local, "first");
            Check(!normal.BootstrapScript.Contains("__NETWIV_BIND_BINARY_RECEIVER__", StringComparison.Ordinal),
                "Non-opt-in Windows/Linux/external backends must retain the original bootstrap behavior.");
            var activation = window.Callbacks.CommitDocument(Fixture.Local, "early", DocumentTransportFeatures.BinaryReplies);
            var script = activation.BootstrapScript;
            var binding = script.IndexOf("bind.value(bridge.receive,epoch);", StringComparison.Ordinal);
            Check(binding > 0 && binding < script.IndexOf("host.__NETWIV_DESKTOP__?.receive", StringComparison.Ordinal)
                && binding < script.IndexOf("netwiv:desktop-ready", StringComparison.Ordinal)
                && !script.Contains("bind.value(bridge.receive,epoch,", StringComparison.Ordinal),
                "Opt-in must bind the actual lexical receiver and epoch before old/public callbacks without passing capability.");
            Check(window.IsDocumentCurrent(activation.Epoch), "Native commit must support transport opt-in before host attachment.");
            window.Attach(new RawHost());
            Expect<ArgumentOutOfRangeException>(() => window.Callbacks.CommitDocument(Fixture.Local, "invalid", (DocumentTransportFeatures)4));
        }
        finally { session.End(); }
        using var fixture = new FeatureFixture();
        var source = fixture.Create("source"); var destination = fixture.Create("destination");
        var creation = source.CreateWebViewAsync("moving", new(), new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => creation.IsCompleted);
        var child = creation.GetAwaiter().GetResult();
        var native = fixture.Backend.Windows.First().Children.Single();
        DocumentActivation? deferred = null;
        native.DuringNativeReparent = () => deferred = child.Callbacks.CommitDocument(Fixture.Local, "pending", DocumentTransportFeatures.BinaryReplies);
        var move = child.ReparentAsync(destination, new(0, 0, 100, 100)).AsTask();
        fixture.Until(() => move.IsCompleted); move.GetAwaiter().GetResult();
        Check(deferred is { IsDeferred: true, BootstrapScript.Length: 0 }, "A deferred child commit cannot bind a receiver or mint transport authority.");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Expect<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private sealed class Pending(GuardedBinaryDocumentChunk chunk)
    {
        internal GuardedBinaryDocumentChunk Chunk { get; } = chunk;
        internal TaskCompletionSource Terminal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancelObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class RawHost : IWindowHost, IChildWebViewHost, IGuardedBinaryDocumentHost, IGuardedUtf8DocumentHost
    {
        private readonly SemaphoreSlim slots = new(2, 2);
        internal ConcurrentBag<GuardedBinaryDocumentChunk> Entered { get; } = [];
        internal ConcurrentBag<Pending> Received { get; } = [];
        internal ConcurrentBag<string> Controls { get; } = [];
        internal int Utf8Calls { get; private set; }
        public async ValueTask DeliverBinaryAsync(GuardedBinaryDocumentChunk chunk)
        {
            chunk.ValidateTarget(this); Entered.Add(chunk);
            await slots.WaitAsync(chunk.RequestCancellation).ConfigureAwait(false);
            try
            {
                chunk.ValidateTarget(this);
                var pending = new Pending(chunk);
                using var cancellation = chunk.RequestCancellation.Register(() => pending.CancelObserved.TrySetResult());
                Received.Add(pending);
                await pending.Terminal.Task.ConfigureAwait(false);
            }
            finally { slots.Release(); }
        }
        public ValueTask EvaluateDocumentAsync(GuardedUtf8DocumentScript script) { Utf8Calls++; throw new Exception("Raw fallback is forbidden after selection."); }
        public ValueTask EvaluateDocumentAsync(string nonce, string script) { Controls.Add(script); return ValueTask.CompletedTask; }
        public IWebViewHost WebView => this;
        public IWindowHost Parent => this;
        public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
        public ValueTask NavigateAsync(Uri uri) => ValueTask.CompletedTask;
        public ValueTask CloseAsync() => ValueTask.CompletedTask;
        public ValueTask FocusAsync() => ValueTask.CompletedTask;
        public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
        public ValueTask ShowAsync() => ValueTask.CompletedTask;
        public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
        public ValueTask SetBoundsAsync(LogicalRect bounds) => ValueTask.CompletedTask;
        public ValueTask SetVisibleAsync(bool visible) => ValueTask.CompletedTask;
        public ValueTask ReparentAsync(IWindowHost parent, LogicalRect bounds) => ValueTask.CompletedTask;
        public ValueTask RefreshDocumentAsync() => ValueTask.CompletedTask;
    }
    private sealed class BodyStream() : MemoryStream(new byte[49153])
    {
        internal bool Disposed { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            Check(destination.Length == 49152 && destination.Span.IndexOfAnyExcept((byte)0) < 0,
                "The first read must expose only the zeroed payload region, independent of pool capacity.");
            var count = await base.ReadAsync(destination, cancellationToken);
            destination.Span[0] = 53;
            return count;
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
    private sealed class RawFixture : IDisposable
    {
        internal QueuedUiDispatcher Dispatcher { get; } = new(() => { });
        internal DesktopSession Session { get; }
        internal RawHost Host { get; } = new();
        internal BodyStream Body { get; } = new();
        internal WebViewCallbacks Callbacks { get; }
        internal DocumentActivation Activation { get; }
        internal RawFixture(bool child)
        {
            var registry = new EndpointRegistry(); var permissions = new EndpointPermissions();
            registry.AddBinary("raw", TestJsonContext.Default.String,
                (string _, EndpointContext _, CancellationToken _) => ValueTask.FromResult<Stream>(Body));
            permissions.AllowLocal("raw");
            Session = new(new DeferredBackend(), registry, permissions, exitOnLastWindowClose: false);
            Session.Start(Dispatcher, Fixture.Local);
            var window = new DesktopWindow(Session, "owner", registry, permissions); window.Attach(Host);
            if (child)
            {
                var view = new DesktopWebView(window, "child", registry, permissions); view.Attach(Host); Callbacks = view.Callbacks;
            }
            else Callbacks = window.Callbacks;
            Activation = Callbacks.CommitDocument(Fixture.Local, "native", DocumentTransportFeatures.BinaryReplies);
        }
        internal void Send(string id, string type = "stream", bool binaryBytes = false) => Callbacks.MessageReceived(new(
            "{\"version\":1,\"type\":\"" + type + "\",\"id\":\"" + id + "\",\"endpoint\":\"raw\",\"args\":\"\",\"credits\":2,\"epoch\":\""
            + Activation.Epoch + "\",\"capability\":\"" + Activation.Capability + "\"" + (binaryBytes ? ",\"binaryBytes\":true" : "")
            + "}", Fixture.Local, NativeFrameKind.MainFrame));
        internal void Until(Func<bool> done)
        {
            var watch = Stopwatch.StartNew();
            while (!done() && watch.Elapsed < TimeSpan.FromSeconds(5)) { Dispatcher.Drain(); Thread.Sleep(1); }
            Check(done(), "Raw fixture timed out.");
        }
        public void Dispose() { Callbacks.InvalidateDocument(); Session.End(); }
    }
}
