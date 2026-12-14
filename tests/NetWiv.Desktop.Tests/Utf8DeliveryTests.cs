using System.Diagnostics;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NetWiv.Desktop;

internal static class Utf8DeliveryTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("UTF8 binary frames exactly match guarded string fallback", EncodingEquivalence),
        ("UTF8 scratch grows on demand and clears short tails", ScratchGrowth),
        ("UTF8 JSON item delivery preserves escaping, credit and borrow lifetime", JsonItems),
        ("UTF8 native completion owns stable storage through success error and cancellation", BorrowLifetime),
        ("UTF8 primary and child delivery reject stale epochs and bind exact hosts", DocumentTargets),
        ("UTF8 revocation releases idle scratch and waits for active native borrows", Revocation),
        ("binary streams retain native single flight independently of guest credits", ConcurrentStreams)
    ];

    private static void EncodingEquivalence()
    {
        var identity = new string('\u0001', 240) + "\"\\한😀";
        var prefix = Prefix("nonce-한\"", identity, "epoch");
        foreach (var count in new[] { 0, 1, 2, 3, 49152 })
        foreach (var sequence in new[] { 0L, 9, long.MaxValue })
        {
            var bytes = new byte[count]; new Random(142).NextBytes(bytes);
            var utf8 = new Utf8Host { Immediate = true };
            var fallback = new Host();
            using var delivery = new BinaryDeliveryBuffer(prefix, "nonce-한\"");
            delivery.DeliverAsync(utf8, sequence, bytes).GetAwaiter().GetResult();
            delivery.DeliverAsync(fallback, sequence, bytes).GetAwaiter().GetResult();
            Check(utf8.Frames.Single() == fallback.Frames.Single(), "UTF8 and string delivery must have identical script semantics.");
            Check(utf8.Borrows.Single().Storage.Length < 80 * 1024 && utf8.Borrows.Single().Storage.All(value => value == 0),
                "Scratch must remain SOH-sized and be cleared after native completion.");
        }
        // Preserve accepted behavior for unusual backend-provided nonces that exceed the SOH bound.
        var large = new Utf8Host { Immediate = true };
        using var oversizedPrefix = new BinaryDeliveryBuffer(Prefix(new string('n', 20000), "id", "epoch"), new string('n', 20000));
        oversizedPrefix.DeliverAsync(large, 0, new byte[] { 1 }).GetAwaiter().GetResult();
        Check(large.Borrows.Count == 0 && large.Frames.Count == 1, "An oversized prefix must use the existing string fallback.");
    }

    private static void ScratchGrowth()
    {
        var host = new Utf8Host { Immediate = true };
        using var delivery = new BinaryDeliveryBuffer(Prefix("nonce", "id", "epoch"), "nonce");
        foreach (var count in new[] { 1, 3000, 49152, 1 })
        {
            var bytes = new byte[count]; new Random(841).NextBytes(bytes);
            delivery.DeliverAsync(host, count, bytes).GetAwaiter().GetResult();
            Check(host.Frames.Last() == delivery.CreateString(count, bytes), "Growing a frame must preserve exact contents.");
            Check(host.Borrows.Last().Storage.All(value => value == 0), "Released scratch must contain no bytes from earlier frames.");
        }
        Check(host.Borrows.First().Storage.Length < 4096 && host.Borrows[2].Storage.Length < 80 * 1024
            && ReferenceEquals(host.Borrows[2].Storage, host.Borrows[3].Storage), "Tiny replies must not preallocate a maximum frame or shrink a reusable one.");
    }

    private static void JsonItems()
    {
        using var fixture = new DeliveryFixture(false);
        const string id = "item\0\"\\\u00e9";
        fixture.Endpoints.AddStream("bytes", TestJsonContext.Default.String, TestJsonContext.Default.String,
            (string _, EndpointContext _, CancellationToken _) => Items());
        fixture.Permissions.AllowLocal("bytes");
        fixture.Send(id);
        fixture.Until(() => fixture.Host.Borrows.Count == 1);
        var first = fixture.Host.Borrows.Single();
        var frame = Parse(Encoding.UTF8.GetString(first.Script.Script.Span));
        Check(frame.GetProperty("id").GetString() == id && frame.GetProperty("value").GetString() == id
            && frame.GetProperty("sequence").GetString() == "0", "UTF8 item payload and escaped identity must survive transport.");
        fixture.Send(id, "credit", "0"); fixture.Ui.Drain();
        Check(fixture.Host.Borrows.Count == 1, "A guest credit must not advance an active UTF8 borrow.");
        first.Completion.SetResult();
        fixture.Until(() => fixture.Host.Borrows.Count == 2);
        Throws<ObjectDisposedException>(() => _ = first.Script.Script);
        var second = fixture.Host.Borrows.Last();
        Check(Parse(Encoding.UTF8.GetString(second.Script.Script.Span)).GetProperty("sequence").GetString() == "1", "Expected sequential delivery.");
        second.Completion.SetResult();
        fixture.Until(() => fixture.Host.Frames.Any(script => script.Contains("\"type\":\"stream-end\"", StringComparison.Ordinal)));
        Throws<ObjectDisposedException>(() => _ = second.Script.Script);

        static async IAsyncEnumerable<string> Items()
        {
            yield return id;
            await Task.Yield();
            yield return "next";
        }
    }

    private static void BorrowLifetime()
    {
        foreach (var outcome in new[] { "success", "error", "cancelled" })
        {
            var host = new Utf8Host();
            using var delivery = new BinaryDeliveryBuffer(Prefix("nonce", "id", "epoch"), "nonce");
            var task = delivery.DeliverAsync(host, 0, new byte[] { 7, 8, 9 }).AsTask();
            var borrow = host.Borrows.Single();
            Check(!task.IsCompleted && borrow.Storage.Any(value => value != 0), "Native pending delivery must retain its bytes.");
            Throws<InvalidOperationException>(() => delivery.DeliverAsync(host, 1, new byte[] { 1 }).GetAwaiter().GetResult());
            Throws<InvalidOperationException>(delivery.Dispose);
            Throws<ArgumentException>(() => borrow.Script.ValidateTarget(new Host()));
            borrow.Script.ValidateTarget(host);
            var saved = borrow.Script.Script.ToArray();
            Check(saved.SequenceEqual(borrow.Script.Script.ToArray()), "The borrowed frame must stay stable until completion.");
            if (outcome == "error") borrow.Completion.SetException(new InvalidOperationException("native evaluation failed"));
            else if (outcome == "cancelled") borrow.Completion.SetCanceled();
            else borrow.Completion.SetResult();
            if (outcome == "error") Throws<InvalidOperationException>(() => task.GetAwaiter().GetResult());
            else if (outcome == "cancelled") Throws<OperationCanceledException>(() => task.GetAwaiter().GetResult());
            else task.GetAwaiter().GetResult();
            Check(borrow.Storage.All(value => value == 0), "Native success/error/cancellation must all clear the complete storage.");
            Throws<ObjectDisposedException>(() => _ = borrow.Script.Script);
            host.Immediate = true;
            delivery.DeliverAsync(host, 1, new byte[] { 10 }).GetAwaiter().GetResult();
            Check(ReferenceEquals(borrow.Storage, host.Borrows.Last().Storage), "Only completed native delivery permits buffer reuse.");
        }
    }

    private static void DocumentTargets()
    {
        foreach (var child in new[] { false, true })
        {
            using var fixture = new DeliveryFixture(child);
            using var delivery = new BinaryDeliveryBuffer(Prefix(fixture.Nonce, "id", fixture.Activation.Epoch), fixture.Nonce);
            var stale = fixture.Owner.DeliverBinaryAsync(fixture.Activation.Epoch, fixture.Nonce, delivery, 0, new byte[] { 1 }).AsTask();
            fixture.Callbacks.InvalidateDocument();
            fixture.Until(() => stale.IsCompleted); stale.GetAwaiter().GetResult();
            Check(fixture.Host.Borrows.Count == 0, "Revocation before queued admission cannot deliver to primary or child hosts.");
            fixture.Activate();
            using var current = new BinaryDeliveryBuffer(Prefix(fixture.Nonce, "id", fixture.Activation.Epoch), fixture.Nonce);
            var pending = fixture.Owner.DeliverBinaryAsync(fixture.Activation.Epoch, fixture.Nonce, current, 0, new byte[] { 2 }).AsTask();
            fixture.Until(() => fixture.Host.Borrows.Count == 1);
            var borrow = fixture.Host.Borrows.Single();
            borrow.Script.ValidateTarget(fixture.Host);
            Throws<ArgumentException>(() => borrow.Script.ValidateTarget(fixture.OtherHost));
            Check(fixture.Host.Frames.Single(frame => frame.Contains("\"encoding\":\"base64\"", StringComparison.Ordinal)).StartsWith("if(this.__NETWIV_DOCUMENT_NONCE__===", StringComparison.Ordinal),
                "UTF8 execution must use the actual native this receiver guard.");
            fixture.Callbacks.InvalidateDocument();
            Check(!pending.IsCompleted && borrow.Storage.Any(value => value != 0), "Revocation must not release native-owned storage early.");
            borrow.Completion.SetCanceled();
            fixture.Until(() => pending.IsCompleted);
            Throws<OperationCanceledException>(() => pending.GetAwaiter().GetResult());
            Check(borrow.Storage.All(value => value == 0) && fixture.Session.Failure is null, "Revoked native completion clears storage without failing the session.");
        }
    }

    private static void ConcurrentStreams()
    {
        using var fixture = new DeliveryFixture(false);
        var streams = new ConcurrentBag<CountedStream>();
        fixture.Endpoints.AddBinary("bytes", TestJsonContext.Default.String,
            (string _, EndpointContext _, CancellationToken _) =>
            {
                var stream = new CountedStream(new byte[49153]); streams.Add(stream);
                return ValueTask.FromResult<Stream>(stream);
            });
        fixture.Permissions.AllowLocal("bytes");
        fixture.Send("first"); fixture.Send("second");
        fixture.Until(() => fixture.Host.Borrows.Count == 2);
        Check(streams.Count == 2 && streams.All(stream => stream.Reads == 1), "Independent streams must each make progress without global serialization.");
        var first = fixture.Host.Borrows[0]; var second = fixture.Host.Borrows[1];
        Check(!ReferenceEquals(first.Storage, second.Storage), "Concurrent streams cannot borrow each other's scratch.");
        fixture.Send("first", "credit", "0"); fixture.Send("second", "credit", "0");
        fixture.Ui.Drain();
        Check(streams.All(stream => stream.Reads == 1), "Early guest credit must not recycle native delivery storage or advance its producer.");
        first.Completion.SetResult(); second.Completion.SetResult();
        fixture.Until(() => fixture.Host.Borrows.Count == 4);
        Check(streams.All(stream => stream.Reads == 2),
            "Native completion must allow the next item without overlapping a stream's borrow.");
        Throws<ObjectDisposedException>(() => _ = first.Script.Script);
        Throws<ObjectDisposedException>(() => _ = second.Script.Script);
        foreach (var borrow in fixture.Host.Borrows.Skip(2)) borrow.Completion.SetResult();
        fixture.Send("first", "credit", "1"); fixture.Send("second", "credit", "1");
        fixture.Until(() => fixture.Host.Frames.Count(frame => frame.Contains("\"type\":\"stream-end\"", StringComparison.Ordinal)) == 2);
        var items = fixture.Host.Frames.Where(frame => frame.Contains("\"encoding\":\"base64\"", StringComparison.Ordinal)).ToArray();
        foreach (var id in new[] { "first", "second" })
        {
            var own = items.Select(Parse).Where(frame => frame.GetProperty("id").GetString() == id).ToArray();
            Check(own.Select(frame => frame.GetProperty("sequence").GetString()).SequenceEqual(new[] { "0", "1" })
                && own.Sum(frame => Convert.FromBase64String(frame.GetProperty("data").GetString()!).Length) == 49153,
                "Each stream must preserve exact bytes and strict sequence independently.");
        }
        Check(streams.All(stream => stream.Disposed) && fixture.Session.Failure is null, "EOF must dispose both producers and complete without session failure.");
    }

    private static void Revocation()
    {
        using var lifetime = new CancellationTokenSource();
        using var idle = CreateIdle(lifetime.Token, out var weak);
        lifetime.Cancel();
        Collect();
        Check(!weak.TryGetTarget(out _), "Idle scratch must detach promptly even if its producer remains alive after revocation.");
        Throws<OperationCanceledException>(() => idle.DeliverAsync(new Utf8Host(), 1, new byte[] { 1 }).GetAwaiter().GetResult());
        GC.KeepAlive(idle);

        using var activeLifetime = new CancellationTokenSource();
        using var active = CreateRevokedActive(activeLifetime, out var activeWeak);
        Collect();
        Check(!activeWeak.TryGetTarget(out _), "A revoked active borrow must detach after native completion.");
        GC.KeepAlive(active);

        using var fixture = new DeliveryFixture(false);
        var read = new IgnoringReadStream();
        fixture.Endpoints.AddBinary("bytes", TestJsonContext.Default.String,
            (string _, EndpointContext context, CancellationToken _) =>
            { read.DocumentLifetime = context.DocumentLifetime; return ValueTask.FromResult<Stream>(read); });
        fixture.Permissions.AllowLocal("bytes");
        var retained = BeginIgnoredRead(fixture, read);
        fixture.Callbacks.InvalidateDocument();
        fixture.Until(() => read.DocumentLifetime.IsCancellationRequested);
        // Keep the ignored read alive and observe actual scratch collection through a weak reference,
        // rather than inferring release from a timing delay after CancelAsync notification.
        fixture.Until(() => { GC.Collect(); return !retained.TryGetTarget(out _); });
        Check(!read.PendingRead.Task.IsCompleted, "Scratch release cannot require an uncooperative producer read to finish.");
        read.PendingRead.SetResult(0);
        fixture.Until(() => read.Disposed);
        Check(fixture.Session.Failure is null, "Completing the abandoned producer must not fail the live session.");

        static void Collect() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BinaryDeliveryBuffer CreateIdle(CancellationToken lifetime, out WeakReference<byte[]> weak)
    {
        var host = new Utf8Host { Immediate = true };
        var delivery = new BinaryDeliveryBuffer(Prefix("nonce", "id", "epoch"), "nonce", lifetime);
        delivery.DeliverAsync(host, 0, new byte[] { 1 }).GetAwaiter().GetResult();
        weak = new(host.Borrows.Single().Storage);
        return delivery;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BinaryDeliveryBuffer CreateRevokedActive(CancellationTokenSource lifetime, out WeakReference<byte[]> weak)
    {
        var host = new Utf8Host();
        var delivery = new BinaryDeliveryBuffer(Prefix("nonce", "id", "epoch"), "nonce", lifetime.Token);
        var pending = delivery.DeliverAsync(host, 0, new byte[] { 1, 2, 3 }).AsTask();
        var borrow = host.Borrows.Single();
        var before = borrow.Script.Script.ToArray();
        lifetime.Cancel();
        Check(!pending.IsCompleted && before.SequenceEqual(borrow.Script.Script.ToArray()), "Cancellation cannot expire or alter an active native borrow.");
        borrow.Completion.SetResult(); pending.GetAwaiter().GetResult();
        Check(borrow.Storage.All(value => value == 0), "The revoked borrow must be cleared after native completion.");
        weak = new(borrow.Storage);
        return delivery;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<byte[]> BeginIgnoredRead(DeliveryFixture fixture, IgnoringReadStream read)
    {
        fixture.Send("ignored"); fixture.Until(() => fixture.Host.Borrows.Count == 1);
        var borrow = fixture.Host.Borrows.Single();
        var weak = new WeakReference<byte[]>(borrow.Storage);
        borrow.Completion.SetResult();
        fixture.Until(() => read.Reads == 2);
        fixture.Host.Borrows.Clear();
        return weak;
    }

    private static string Prefix(string nonce, string id, string epoch) => "if(this.__NETWIV_DOCUMENT_NONCE__===" + Quote(nonce)
        + "){this.__NETWIV_DESKTOP__?.receive({\"type\":\"stream-item\",\"version\":1,\"id\":" + Quote(id) + ",\"epoch\":" + Quote(epoch) + ",\"sequence\":\"";
    private static string Quote(string value) => JsonSerializer.Serialize(value, TestJsonContext.Default.String);
    private static JsonElement Parse(string script)
    {
        using var json = JsonDocument.Parse(script[(script.IndexOf(".receive(", StringComparison.Ordinal) + 9)..^3]);
        return json.RootElement.Clone();
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Throws<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }

    private class Host : IWindowHost, IChildWebViewHost
    {
        internal List<string> Frames { get; } = [];
        public IWebViewHost WebView => this;
        public IWindowHost Parent => this;
        public ValueTask EvaluateDocumentAsync(string nonce, string script) { Frames.Add(script); return ValueTask.CompletedTask; }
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
    private sealed record Borrow(GuardedUtf8DocumentScript Script, byte[] Storage, TaskCompletionSource Completion);
    private sealed class Utf8Host : Host, IGuardedUtf8DocumentHost
    {
        internal List<Borrow> Borrows { get; } = [];
        internal bool Immediate { get; set; }
        public ValueTask EvaluateDocumentAsync(GuardedUtf8DocumentScript script)
        {
            script.ValidateTarget(this);
            Check(MemoryMarshal.TryGetArray(script.Script, out var storage), "The framework must supply owned bounded storage.");
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Borrows.Add(new(script, storage.Array!, completion));
            Frames.Add(Encoding.UTF8.GetString(script.Script.Span));
            if (Immediate) completion.SetResult();
            return new(completion.Task);
        }
    }
    private sealed class CountedStream(byte[] bytes) : MemoryStream(bytes)
    {
        internal int Reads { get; private set; }
        internal bool Disposed { get; private set; }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { Reads++; return base.ReadAsync(buffer, cancellationToken); }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
    private sealed class IgnoringReadStream : MemoryStream
    {
        internal int Reads { get; private set; }
        internal bool Disposed { get; private set; }
        internal CancellationToken DocumentLifetime { get; set; }
        internal TaskCompletionSource<int> PendingRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (Reads != 1) return new(PendingRead.Task);
            buffer.Span[0] = 42;
            return ValueTask.FromResult(1);
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
    private sealed class DeliveryFixture : IDisposable
    {
        internal QueuedUiDispatcher Ui { get; } = new(() => { }, drainBudget: 1);
        internal EndpointRegistry Endpoints { get; } = new();
        internal EndpointPermissions Permissions { get; } = new();
        internal DesktopSession Session { get; }
        internal Utf8Host Host { get; } = new();
        internal Host OtherHost { get; } = new();
        internal IDocumentOwner Owner { get; }
        internal WebViewCallbacks Callbacks { get; }
        internal DocumentActivation Activation { get; private set; } = null!;
        internal string Nonce { get; private set; } = "";
        private int generation;
        internal DeliveryFixture(bool child)
        {
            Session = new(new DeferredBackend(), Endpoints, Permissions, exitOnLastWindowClose: false);
            Session.Start(Ui, Fixture.Local);
            var window = new DesktopWindow(Session, "owner", Endpoints, Permissions);
            window.Attach(child ? OtherHost : Host);
            if (child)
            {
                var view = new DesktopWebView(window, "child", Endpoints, Permissions); view.Attach(Host);
                Owner = view; Callbacks = view.Callbacks;
            }
            else { Owner = window; Callbacks = window.Callbacks; }
            Activate();
        }
        internal void Activate() { Nonce = "native-" + ++generation; Activation = Callbacks.CommitDocument(Fixture.Local, Nonce); }
        internal void Send(string id, string type = "stream", string? sequence = null)
        {
            var json = "{\"version\":1,\"type\":" + Quote(type) + ",\"id\":" + Quote(id)
                + ",\"epoch\":" + Quote(Activation.Epoch) + ",\"capability\":" + Quote(Activation.Capability)
                + (sequence is null ? ",\"endpoint\":\"bytes\",\"args\":\"\",\"credits\":2" : ",\"sequence\":" + Quote(sequence)) + "}";
            Callbacks.MessageReceived(new(json, Fixture.Local, NativeFrameKind.MainFrame));
        }
        internal void Until(Func<bool> done)
        {
            var watch = Stopwatch.StartNew();
            while (!done() && watch.Elapsed < TimeSpan.FromSeconds(5)) { Ui.Drain(); Thread.Sleep(1); }
            Check(done(), "UTF8 fixture timed out.");
        }
        public void Dispose() { Callbacks.InvalidateDocument(); Session.End(); }
    }
}
