using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks.Sources;
using NetWiv.Desktop;

if (args is ["--print-bootstrap", var source])
{
    var owner = new DeliveryOwner(new Uri(source));
    var registry = new EndpointRegistry();
    registry.Add("large", Json.Default.Int32, Json.Default.Int32, (int value, EndpointContext _, CancellationToken _) => ValueTask.FromResult(value));
    registry.SetJsonLimits("large", requestBytes: 2 * 1024 * 1024);
    var grants = new EndpointPermissions();
    grants.AllowLocal("large");
    var document = new DocumentSession(owner, registry, grants);
    Console.WriteLine(document.Commit(owner.LocalBase, "bootstrap-nonce").BootstrapScript);
    document.Invalidate();
    return;
}
if (args is ["--print-deliveries"])
{
    using var unary = new Fixture(registry => registry.Add("items", Json.Default.Int32, Json.Default.Int32,
        (int value, EndpointContext _, CancellationToken _) => ValueTask.FromResult(value)));
    unary.Send("reply", "invoke"); unary.Pump.Until(() => unary.Results == 1);
    using var binary = new Fixture(registry => registry.AddBinary("items", Json.Default.Int32,
        (int _, EndpointContext _, CancellationToken _) => ValueTask.FromResult<Stream>(new MemoryStream([0, 1, 255]))));
    binary.Send("bytes", credits: 2); binary.Pump.Until(() => binary.Ends == 1);
    unary.Activate(); unary.Pump.Until(() => unary.Evaluations.Any(script => script.Contains("type:'closed'", StringComparison.Ordinal)));
    Console.WriteLine(JsonSerializer.Serialize(new[] {
        unary.Evaluations.First(script => script.Contains("\"type\":\"result\"", StringComparison.Ordinal)),
        binary.Evaluations.First(script => script.Contains("\"encoding\":\"base64\"", StringComparison.Ordinal)),
        unary.Evaluations.First(script => script.Contains("type:'closed'", StringComparison.Ordinal))
    }, Json.Default.StringArray));
    return;
}

var tests = new (string Name, Action Run)[]
{
    ("stream producer advances only with bounded consumption credit", Backpressure),
    ("invalid and forged stream opens preserve document authority", Admission),
    ("credit gaps duplicates and unsent acknowledgements terminate once", InvalidCredit),
    ("stream cancellation and navigation dispose producers", Cancellation),
    ("aggregate outstanding items are bounded across streams", AggregateBudget),
    ("navigation revokes reservations before an uncooperative old producer returns", RevokedReservations),
    ("binary bytes use bounded base64 chunks and dispose the source", Binary),
    ("JSON limits count actual escaped bytes without rejecting UTF8 capacity hints", JsonLimits),
    ("document lifetime outlives request completion and revokes at navigation", DocumentLifetime),
    ("upload waits for actual full chunk consumption before granting credit", UploadBackpressure),
    ("empty and large uploads stream through bounded chunks", UploadContent),
    ("malformed upload chunks sequences and EOF fail once", UploadMalformed),
    ("upload capacity cancellation and navigation revoke reservations immediately", UploadRevocation),
    ("upload grant and host policy run before body admission", UploadPolicy),
    ("early handler return discards upload data and rejects late replay", UploadEarlyReturn),
    ("only revoked document delivery cancellation is ignored", DeliveryCancellation)
};
foreach (var check in tests) { check.Run(); Console.WriteLine("PASS " + check.Name); }
Console.WriteLine($"PASS {tests.Length} document protocol checks");

static void Backpressure()
{
    var moved = 0;
    using var f = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.Int32,
        (int count, EndpointContext _, CancellationToken cancellation) => Items(count, () => Interlocked.Increment(ref moved), cancellation)));
    f.Send("s", credits: 2, args: "4");
    f.WaitForCredit(1, 2);
    Check(moved == 2 && f.Items == 2 && f.Ends == 0, "No producer prefetch without credit.");
    f.Send("s", "credit", sequence: "0"); f.WaitForCredit(1, 3);
    Check(moved == 3 && f.Items == 3, "One credit permits one advance.");
    f.Send("s", "credit", sequence: "1"); f.WaitForCredit(1, 4);
    Check(moved == 4 && f.Items == 4 && f.Ends == 0, "EOF also requires credit.");
    f.Send("s", "credit", sequence: "2"); f.Pump.Until(() => f.Ends == 1);
    Check(f.Frames.Last().GetProperty("sequence").GetString() == "4", "EOF sequence must equal emitted item count.");
    f.Send("s", "credit", sequence: "3"); f.Drain();
    Check(f.Ends == 1, "Late credit cannot create another terminal.");
}

static void Admission()
{
    var moved = 0;
    using var f = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.Int32,
        (int count, EndpointContext _, CancellationToken cancellation) => Items(count, () => Interlocked.Increment(ref moved), cancellation)));
    f.Send("bad", credits: 0); f.Pump.Until(() => f.Ends == 1);
    Check(f.Error == "invalid_arguments" && moved == 0, "Invalid credit must fail before enumeration.");
    f.Send("forged", capability: "forged");
    f.Send("frame", frame: NativeFrameKind.Subframe);
    f.Send("origin", source: new Uri("https://remote.invalid/"));
    f.Drain(); Check(f.Frames.Count == 1 && moved == 0, "Native provenance cannot be forged by the envelope.");
    f.Send("empty", args: "0"); f.Pump.Until(() => f.Ends == 2);
    Check(f.Frames.Last().GetProperty("sequence").GetString() == "0", "Empty streams complete at sequence zero.");
}

static void InvalidCredit()
{
    foreach (var sequence in new[] { "1", "-1", "00", "9223372036854775808" })
    {
        using var f = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.Int32,
            (int count, EndpointContext _, CancellationToken cancellation) => Items(count, null, cancellation)));
        f.Send("s", credits: 1, args: "5"); f.Pump.Until(() => f.Items == 1);
        f.Send("s", "credit", sequence: sequence); f.Pump.Until(() => f.Ends == 1);
        Check(f.Error == "protocol_error", "Out-of-order/unsent credit must fail.");
    }
    using var duplicate = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.Int32,
        (int count, EndpointContext _, CancellationToken cancellation) => Items(count, null, cancellation)));
    duplicate.Send("s", credits: 1, args: "5"); duplicate.Pump.Until(() => duplicate.Items == 1);
    duplicate.Send("s", "credit", sequence: "0"); duplicate.Pump.Until(() => duplicate.Items == 2);
    duplicate.Send("s", "credit", sequence: "0"); duplicate.Pump.Until(() => duplicate.Ends == 1);
    Check(duplicate.Error == "protocol_error", "Duplicate acknowledgement cannot mint credit.");
}

static void Cancellation()
{
    using var disposal = new CountdownEvent(2);
    using var f = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.Int32,
        (int count, EndpointContext _, CancellationToken cancellation) => DisposingItems(count, () => disposal.Signal(), cancellation)));
    f.Send("s", credits: 1, args: "5"); f.Pump.Until(() => f.Items == 1);
    f.Send("s", "cancel"); f.Pump.Until(() => f.Ends == 1);
    Check(disposal.CurrentCount == 1 && f.Error == "cancelled", "Cancel must be a distinct terminal.");
    f.Send("next", credits: 1, args: "5"); f.Pump.Until(() => f.Items == 2);
    f.Activate(); Check(disposal.Wait(TimeSpan.FromSeconds(30)), "Navigation must dispose the producer.");
    Check(f.Ends == 1, "Old document completion must be discarded.");
}

static void AggregateBudget()
{
    var moved = 0;
    using var f = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.Int32,
        (int count, EndpointContext _, CancellationToken cancellation) => Items(count, () => Interlocked.Increment(ref moved), cancellation)));
    for (var index = 0; index < 8; index++) f.Send("s" + index, credits: 32, args: "100");
    f.WaitForCredit(8, 32);
    Check(moved == 32 && f.Items == 32, "The view has one shared 32-item budget.");
    var first = f.Frames.First();
    f.Send(first.GetProperty("id").GetString()!, "credit", sequence: "0");
    f.WaitForCredit(8, 33);
    Check(moved == 33 && f.Items == 33, "One consumed item restores exactly one aggregate permit.");
}

static void Binary()
{
    var bytes = Enumerable.Range(0, 150000).Select(index => (byte)(index % 251)).ToArray();
    var body = new TrackedStream(bytes);
    using var f = new Fixture(registry => registry.AddBinary("items", Json.Default.Int32,
        (int _, EndpointContext _, CancellationToken _) => ValueTask.FromResult<Stream>(body)));
    f.Send("binary", credits: 8);
    f.Pump.Until(() => f.Ends == 1);
    using var received = new MemoryStream();
    foreach (var item in f.Frames.Where(frame => frame.GetProperty("type").GetString() == "stream-item"))
    {
        Check(item.GetProperty("encoding").GetString() == "base64" && !item.TryGetProperty("value", out _), "Binary must never become a JSON byte array.");
        var chunk = Convert.FromBase64String(item.GetProperty("data").GetString()!);
        Check(chunk.Length <= 48 * 1024, "Binary chunk bound.");
        Check(item.GetRawText().Length < 67 * 1024, "Base64 must not expand again through HTML escaping.");
        received.Write(chunk);
    }
    Check(received.ToArray().SequenceEqual(bytes) && body.Disposed, "Binary content and ownership must survive chunking.");
}

static void RevokedReservations()
{
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var finished = new CountdownEvent(32);
    using var started = new CountdownEvent(32);
    var owner = Environment.CurrentManagedThreadId;
    var onOwner = 0;
    async IAsyncEnumerable<int> Blocked()
    {
        if (Environment.CurrentManagedThreadId == owner) Interlocked.Increment(ref onOwner);
        started.Signal();
        await release.Task.ConfigureAwait(false); // Intentionally ignores cancellation.
        try { yield return 5; }
        finally { finished.Signal(); }
    }
    using var f = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.Int32,
        (int count, EndpointContext _, CancellationToken token) => count < 0 ? Blocked() : Items(count, null, token)));
    try
    {
        for (var index = 0; index < 32; index++) f.Send("old" + index, args: "-1");
        f.Drain();
        Check(started.Wait(TimeSpan.FromSeconds(30)), "Stream admission did not complete.");
        Check(onOwner == 0, "Producer reads must run outside the UI owner thread.");
        f.Activate();
        f.Send("fresh", credits: 2, args: "1");
        f.Pump.Until(() => f.Ends == 1);
        Check(f.Items == 1 && f.Frames.All(frame => frame.GetProperty("id").GetString() == "fresh"),
            "New document work cannot wait on old producer reservations.");
        release.SetResult(); Check(finished.Wait(TimeSpan.FromSeconds(30)), "Revoked handlers did not exit."); f.Drain();
        Check(f.Items == 1 && f.Ends == 1, "Late old producers cannot emit or return a permit twice.");
    }
    finally { release.TrySetResult(); }
}

static void JsonLimits()
{
    foreach (var text in new[] { new string('a', 100000), new string('\n', 100000), new string('한', 30000) })
    {
        using var f = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.String,
            (int _, EndpointContext _, CancellationToken cancellation) => Text(text, cancellation)));
        f.Send("s", credits: 2); f.Pump.Until(() => f.Ends == 1);
        Check(f.Items == 1 && f.Frames.First().GetProperty("value").GetString() == text, "Legal output must not fail a pessimistic writer hint.");
    }
    using var oversized = new Fixture(registry => registry.AddStream("items", Json.Default.Int32, Json.Default.String,
        (int _, EndpointContext _, CancellationToken cancellation) => Text(new string('\n', 150000), cancellation)));
    oversized.Send("s"); oversized.Pump.Until(() => oversized.Ends == 1);
    Check(oversized.Items == 0 && oversized.Error == "message_too_large", "Actual escaped output must stay bounded.");
}

static void DocumentLifetime()
{
    EndpointContext? captured = null;
    using var f = new Fixture(registry => registry.Add("items", Json.Default.Int32, Json.Default.Int32,
        (int value, EndpointContext context, CancellationToken _) => { captured = context; return ValueTask.FromResult(value); }));
    f.Send("call", "invoke"); f.Pump.Until(() => f.Frames.Count == 1);
    Check(captured is { WindowId: "main", WebViewId: "main:main" } && !captured.DocumentLifetime.IsCancellationRequested,
        "Document lifetime must remain active after request disposal.");
    f.Activate();
    Check(captured!.DocumentLifetime.IsCancellationRequested, "Navigation revokes document leases.");
}

static void UploadBackpressure()
{
    var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var f = new Fixture(registry => registry.AddUpload("items", Json.Default.Int32, Json.Default.Int32,
        async (int _, Stream body, EndpointContext _, CancellationToken cancellation) =>
        {
            Check(!body.CanSeek && !body.CanWrite && body.CanRead, "Upload body must only support streaming reads.");
            var buffer = new byte[8];
            var total = await body.ReadAsync(buffer.AsMemory(0, 1), cancellation);
            partial.SetResult(); await resume.Task;
            int count; while ((count = await body.ReadAsync(buffer, cancellation)) != 0) total += count;
            return total;
        }));
    f.Send("u", "upload"); f.Pump.Until(() => f.Ready == 1);
    f.Upload("u", "0", new byte[] { 1, 2, 3 }); f.Pump.Until(partial.Task);
    f.Drain(); Check(f.Credits == 0, "A partial read must not grant credit.");
    resume.SetResult(); f.Pump.Until(() => f.Credits == 1);
    f.Upload("u", "1", end: true); f.Pump.Until(() => f.Results == 1);
    Check(f.Frames.Last().GetProperty("value").GetInt32() == 3, "Upload byte count.");
}

static void UploadContent()
{
    foreach (var size in new[] { 0, 5, 500000 })
    {
        var checksum = 0L;
        using var f = new Fixture(registry => registry.AddUpload("items", Json.Default.Int32, Json.Default.Int32,
            async (int _, Stream body, EndpointContext _, CancellationToken cancellation) =>
            {
                var buffer = new byte[1024]; var total = 0;
                int count; while ((count = await body.ReadAsync(buffer, cancellation)) != 0)
                {
                    total += count; for (var index = 0; index < count; index++) checksum += buffer[index];
                }
                return total;
            }));
        f.Send("u", "upload"); f.Pump.Until(() => f.Ready == 1);
        var sequence = 0;
        for (var offset = 0; offset < size; offset += 49152)
        {
            var bytes = Enumerable.Range(offset, Math.Min(49152, size - offset)).Select(index => (byte)(index % 251)).ToArray();
            f.Upload("u", sequence.ToString(), bytes); sequence++;
            f.Pump.Until(() => f.Credits == sequence);
        }
        f.Upload("u", sequence.ToString(), end: true); f.Pump.Until(() => f.Results == 1);
        Check(f.Frames.Last().GetProperty("value").GetInt32() == size, "Large upload cannot truncate across chunks.");
        Check(checksum == Enumerable.Range(0, size).Sum(index => (long)(index % 251)), "Upload checksum mismatch.");
    }
}

static void UploadMalformed()
{
    foreach (var malformed in new[] { "gap", "duplicate", "empty", "large", "base64", "noncanonical", "eof" })
    {
        using var f = new Fixture(registry => registry.AddUpload("items", Json.Default.Int32, Json.Default.Int32, CountUpload));
        f.Send("u", "upload"); f.Pump.Until(() => f.Ready == 1);
        if (malformed == "gap") f.Upload("u", "1", new byte[] { 1 });
        if (malformed == "duplicate")
        {
            f.Upload("u", "0", new byte[] { 1 }); f.Pump.Until(() => f.Credits == 1); f.Upload("u", "0", new byte[] { 1 });
        }
        if (malformed == "empty") f.Upload("u", "0", encoded: "");
        if (malformed == "large") f.Upload("u", "0", encoded: new string('A', 65540));
        if (malformed == "base64") f.Upload("u", "0", encoded: "***");
        if (malformed == "noncanonical") f.Upload("u", "0", encoded: "Zh==");
        if (malformed == "eof") f.Upload("u", "1", end: true);
        f.Pump.Until(() => f.Results == 1); Check(f.Error == "protocol_error", "Malformed upload must fail with protocol_error.");
        f.Upload("u", "0", end: true); f.Drain(); Check(f.Results == 1, "End replay cannot create a second terminal.");
    }
}

static void UploadRevocation()
{
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var finished = new CountdownEvent(32);
    using var started = new CountdownEvent(32);
    using var f = new Fixture(registry => registry.AddUpload("items", Json.Default.Int32, Json.Default.Int32,
        async (int argument, Stream body, EndpointContext context, CancellationToken cancellation) =>
        {
            if (argument < 0) { started.Signal(); await release.Task; finished.Signal(); return 0; }
            return await CountUpload(argument, body, context, cancellation);
        }));
    try
    {
        for (var index = 0; index < 32; index++) f.Send("old" + index, "upload", args: "-1");
        f.Pump.Until(() => f.Ready == 32);
        Check(started.Wait(TimeSpan.FromSeconds(30)), "Upload admission did not complete.");
        f.Send("over", "upload"); f.Pump.Until(() => f.Results == 1); Check(f.Error == "busy", "Upload admission must be bounded.");
        f.Activate(); f.Send("fresh", "upload"); f.Pump.Until(() => f.Ready == 33);
        f.Send("fresh", "cancel"); f.Pump.Until(() => f.Results == 2); Check(f.Error == "cancelled", "Cancellation wakes a pending body reader.");
        f.Send("empty", "upload"); f.Pump.Until(() => f.Ready == 34);
        f.Upload("empty", "0", end: true); f.Pump.Until(() => f.Results == 3);
        release.SetResult(); Check(finished.Wait(TimeSpan.FromSeconds(30)), "Revoked handlers did not exit."); f.Drain();
        Check(f.Results == 3, "Old uncooperative handlers cannot emit late results or leak admission slots.");
    }
    finally { release.TrySetResult(); }
}

static void UploadPolicy()
{
    var called = 0;
    using var denied = new Fixture(registry => registry.AddUpload("items", Json.Default.Int32, Json.Default.Int32,
        (int _, Stream _, EndpointContext _, CancellationToken _) => { called++; return ValueTask.FromResult(0); }),
        permissions => permissions.RequireRequestPolicy((_, _) => ValueTask.FromResult<JsonElement?>(null)));
    denied.Send("u", "upload"); denied.Pump.Until(() => denied.Results == 1);
    Check(denied.Ready == 0 && called == 0 && denied.Error == "permission_denied", "Host filtering must precede upload ready/body handler.");
}

static void UploadEarlyReturn()
{
    using var f = new Fixture(registry => registry.AddUpload("items", Json.Default.Int32, Json.Default.Int32,
        (int _, Stream _, EndpointContext _, CancellationToken _) => ValueTask.FromResult(7)));
    f.Send("u", "upload"); f.Pump.Until(() => f.Results == 1);
    Check(f.Frames.Last().GetProperty("value").GetInt32() == 7, "Handler may explicitly complete without consuming all input.");
    f.Upload("u", "0", new byte[] { 1, 2 }); f.Upload("u", "1", end: true); f.Drain();
    Check(f.Results == 1 && f.Credits == 0, "Late upload controls cannot resurrect a closed request.");
}

static async ValueTask<int> CountUpload(int argument, Stream body, EndpointContext context, CancellationToken cancellation)
{
    var buffer = new byte[8192]; var total = 0;
    int count; while ((count = await body.ReadAsync(buffer, cancellation)) != 0) total += count;
    return total;
}

static void DeliveryCancellation()
{
    foreach (var mode in new[] { "navigation", "close", "current", "fault" })
    {
        var owner = new DeliveryOwner(new Uri("https://netwiv.localhost/"));
        var endpoints = new EndpointRegistry();
        endpoints.Add("echo", Json.Default.Int32, Json.Default.Int32,
            (int argument, EndpointContext _, CancellationToken _) => ValueTask.FromResult(argument));
        var permissions = new EndpointPermissions(); permissions.AllowLocal("echo");
        var document = new DocumentSession(owner, endpoints, permissions);
        var activation = document.Commit(owner.LocalBase, "nonce-first");
        document.Receive(new NativeWebMessage("{\"type\":\"invoke\",\"version\":1,\"id\":\"pending\",\"endpoint\":\"echo\",\"args\":1,\"epoch\":\""
            + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", owner.LocalBase, NativeFrameKind.MainFrame));
        owner.Dispatcher.Drain();
        Check(owner.Pending.Registered, "The native evaluation must be pending before revocation.");
        if (mode == "navigation") document.Commit(owner.LocalBase, "nonce-second");
        if (mode is "close" or "fault") document.Invalidate();
        owner.Pending.Complete(mode == "fault" ? new IOException("delivery fault") : new OperationCanceledException());
        Check(owner.Pending.ContinuationCompleted, "The delivery catch must finish before checking session failure.");
        if (mode is "navigation" or "close") Check(owner.Failure is null, "Expected cancellation of a revoked document must not poison a live session.");
        else if (mode == "current") Check(owner.Failure is OperationCanceledException, "A current document cancellation must still fail the session.");
        else Check(owner.Failure is IOException, "An ordinary delivery fault must not be hidden by revocation.");
        document.Invalidate();
    }
}

static async IAsyncEnumerable<int> Items(int count, Action? moved, [EnumeratorCancellation] CancellationToken cancellation)
{
    for (var index = 0; index < count; index++) { cancellation.ThrowIfCancellationRequested(); moved?.Invoke(); yield return index; await Task.Yield(); }
}
static async IAsyncEnumerable<int> DisposingItems(int count, Action disposed, [EnumeratorCancellation] CancellationToken cancellation)
{
    try { await foreach (var item in Items(count, null, cancellation)) yield return item; }
    finally { disposed(); }
}
static async IAsyncEnumerable<string> Text(string text, [EnumeratorCancellation] CancellationToken cancellation)
{
    cancellation.ThrowIfCancellationRequested(); yield return text; await Task.CompletedTask;
}
static void Check(bool value, string message) { if (!value) throw new Exception(message); }

sealed class Fixture : IDisposable
{
    private static readonly Uri Local = new("https://netwiv.localhost/");
    public UiTestPump Pump { get; } = new();
    private QueuedUiDispatcher dispatcher => Pump.Dispatcher;
    private readonly DesktopSession session;
    private readonly DesktopWindow window;
    private readonly Host host = new();
    private int nonce;
    public DocumentActivation Activation { get; private set; } = null!;
    public List<JsonElement> Frames => host.Frames;
    public List<string> Evaluations => host.Evaluations;
    public int Items => Frames.Count(frame => frame.GetProperty("type").GetString() == "stream-item");
    public int Ends => Frames.Count(frame => frame.GetProperty("type").GetString() == "stream-end");
    public int Ready => Frames.Count(frame => frame.GetProperty("type").GetString() == "upload-ready");
    public int Credits => Frames.Count(frame => frame.GetProperty("type").GetString() == "upload-credit");
    public int Results => Frames.Count(frame => frame.GetProperty("type").GetString() == "result");
    public string? Error => Frames.Last().TryGetProperty("error", out var error) ? error.GetProperty("code").GetString() : null;
    public Fixture(Action<EndpointRegistry> configure, Action<EndpointPermissions>? configurePermissions = null)
    {
        var registry = new EndpointRegistry(); configure(registry);
        var permissions = new EndpointPermissions(); permissions.AllowLocal("items");
        configurePermissions?.Invoke(permissions);
        session = new DesktopSession(new Backend(), registry, permissions);
        session.Start(dispatcher, Local);
        window = new DesktopWindow(session, "main", registry, permissions); window.Document.CreditBlocked = Pump.Signal;
        window.Attach(host); Activate();
    }
    public void Activate() => Activation = window.Callbacks.CommitDocument(Local, "nonce-" + ++nonce);
    public void Send(string id, string type = "stream", int credits = 1, string args = "0", string? sequence = null,
        string? capability = null, NativeFrameKind frame = NativeFrameKind.MainFrame, Uri? source = null)
    {
        var json = $"{{\"type\":\"{type}\",\"version\":1,\"id\":\"{id}\",\"endpoint\":\"items\",\"args\":{args},\"credits\":{credits},"
            + $"\"epoch\":\"{Activation.Epoch}\",\"capability\":\"{capability ?? Activation.Capability}\""
            + (sequence is null ? "}" : $",\"sequence\":\"{sequence}\"}}");
        window.Callbacks.MessageReceived(new(json, source ?? Local, frame));
    }
    public void Upload(string id, string sequence, byte[]? bytes = null, string? encoded = null, bool end = false)
    {
        var json = $"{{\"type\":\"{(end ? "upload-end" : "upload-item")}\",\"version\":1,\"id\":\"{id}\",\"sequence\":\"{sequence}\","
            + $"\"epoch\":\"{Activation.Epoch}\",\"capability\":\"{Activation.Capability}\""
            + (end ? "}" : ",\"encoding\":\"base64\",\"data\":" + JsonSerializer.Serialize(encoded ?? Convert.ToBase64String(bytes!), Json.Default.String) + "}");
        window.Callbacks.MessageReceived(new(json, Local, NativeFrameKind.MainFrame));
    }
    public void WaitForCredit(int streams, int delivered)
    {
        // A delivered frame does not imply its producer has attempted the next read.
        Pump.Until(() => (Items >= delivered && window.Document.WaitingForStreamCredit == streams) || Ends != 0);
        if (Ends != 0) throw new Exception("Stream ended before reaching the credit barrier.");
    }
    public void Drain() => dispatcher.Drain();
    public void Dispose() { window.Invalidate(); Drain(); session.End(); }
}
sealed class Host : IWindowHost, IWebViewHost
{
    public List<JsonElement> Frames { get; } = [];
    public List<string> Evaluations { get; } = [];
    public IWebViewHost WebView => this;
    public ValueTask EvaluateDocumentAsync(string nonce, string script)
    {
        Evaluations.Add(script);
        var start = script.IndexOf(".receive({\"type\"", StringComparison.Ordinal);
        if (start >= 0) { using var json = JsonDocument.Parse(script[(start + 9)..^3]); Frames.Add(json.RootElement.Clone()); }
        return ValueTask.CompletedTask;
    }
    public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
    public ValueTask NavigateAsync(Uri uri) => ValueTask.CompletedTask;
    public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask CloseAsync() => ValueTask.CompletedTask;
}
sealed class Backend : IDesktopBackend
{
    public void Run(DesktopBackendContext context) => throw new NotSupportedException();
    public void RequestStop() { }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions options, WebViewOptions view, WebViewCallbacks callbacks, CancellationToken cancellation = default)
        => throw new NotSupportedException();
}
sealed class TrackedStream(byte[] bytes) : MemoryStream(bytes)
{
    public bool Disposed { get; private set; }
    protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
}
sealed class DeliveryOwner(Uri localBase) : IDocumentOwner
{
    public string WindowId => "delivery";
    public string WebViewId => "delivery:main";
    public QueuedUiDispatcher Dispatcher { get; } = new(() => { });
    IUiDispatcher IDocumentOwner.Dispatcher => Dispatcher;
    public Uri LocalBase => localBase;
    public PendingEvaluation Pending { get; } = new();
    public Exception? Failure { get; private set; }
    public ValueTask DeliverAsync(string epoch, string nonce, string script) => new(Pending, 0);
    public Task NotifyDocumentClosedAsync(string nonce, string script) => Task.CompletedTask;
    public void FailIfRunning(Exception error) => Failure = error;
    public void OnDocumentInvalidated(string epoch) { }
}
sealed class PendingEvaluation : IValueTaskSource
{
    private Action<object?>? continuation;
    private object? state;
    private Exception? error;
    public bool Registered => continuation is not null;
    public bool ContinuationCompleted { get; private set; }
    public void Complete(Exception failure)
    {
        error = failure;
        try { continuation!(state); }
        finally { ContinuationCompleted = true; }
    }
    public void GetResult(short token) { if (error is { } failure) throw failure; }
    public ValueTaskSourceStatus GetStatus(short token) => error is null ? ValueTaskSourceStatus.Pending : ValueTaskSourceStatus.Faulted;
    public void OnCompleted(Action<object?> callback, object? callbackState, short token, ValueTaskSourceOnCompletedFlags flags)
    {
        continuation = callback; state = callbackState;
    }
}
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
internal partial class Json : JsonSerializerContext;
