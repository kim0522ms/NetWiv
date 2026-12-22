using System.Net;
using System.Net.Sockets;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.Extensions;

await PersistedGrants();
Positioning();
WindowPersistence();
await AssetTransport();
Console.WriteLine("PASS window persistence/positioning, explicit persisted-grant reapproval, bounded loopback asset transport");

static async Task PersistedGrants()
{
    using var fixture = new TemporaryFiles();
    File.WriteAllText(Path.Combine(fixture.Root, "selected.txt"), "synthetic");
    using var files = new ScopedFileSystem(fixture.Root, FilePermissions.Read | FilePermissions.Write);
    await using var store = new PersistedFileGrantStore(files);
    var grant = new PersistedFileGrant("selected", Path.Combine(fixture.Root, "selected.txt"), FileGrantKind.File, FilePermissions.Read);
    await store.RememberAsync(grant);
    var approvals = 0;
    Check((await store.LoadCandidatesAsync()).Count == 1, "Persisted candidate.");
    Check((await store.RestoreAsync((_, _) => { approvals++; return ValueTask.FromResult(false); })).Count == 0 && approvals == 1,
        "Stored paths must not bypass host reapproval.");
    var approved = await store.RestoreAsync((item, _) => ValueTask.FromResult(item == grant));
    Check(approved.Count == 1 && approved[0].Permissions == FilePermissions.Read, "The host approves the exact recorded permissions.");
    await store.RememberAsync(grant with { Id = "expired", ExpiresAt = DateTimeOffset.UnixEpoch });
    approvals = 0;
    Check((await store.RestoreAsync((_, _) => { approvals++; return ValueTask.FromResult(true); })).Count == 1 && approvals == 1,
        "Expired selections must not be presented as restorable authority.");
    await store.ForgetAsync("selected");
    Check((await store.LoadCandidatesAsync()).Count == 1, "Forget persisted selection.");
    await ThrowsAsync<InvalidDataException>(() => store.RememberAsync(grant with { Path = "relative.txt" }));
    await ThrowsAsync<InvalidDataException>(() => store.RememberAsync(grant with { Recursive = true }));
    await ThrowsAsync<InvalidDataException>(() => store.RememberAsync(grant with { Permissions = (FilePermissions)1024 }));
    var link = Path.Combine(fixture.Root, "selected-link.txt");
    try
    {
        File.CreateSymbolicLink(link, grant.Path);
        await ThrowsAsync<UnauthorizedAccessException>(() => store.RememberAsync(grant with { Id = "link", Path = link }));
    }
    catch (UnauthorizedAccessException) { Console.WriteLine("SKIP symbolic-link creation requires host privilege"); }
    await store.RememberAsync(grant with { Id = "replaced" });
    File.Delete(grant.Path);
    Directory.CreateDirectory(grant.Path);
    await ThrowsAsync<InvalidDataException>(() => store.RestoreAsync((_, _) => ValueTask.FromResult(true)));
    Console.WriteLine("PASS persisted candidates require exact host reapproval, expiry/type/permissions/link checks and revocation");
}

static void Positioning()
{
    var monitor = Monitor();
    var snapshot = Snapshot() with { OuterSize = new(200, 100), ScaleFactor = 2 };
    Check(WindowPositioner.Calculate(snapshot, monitor, WindowAnchor.Center) == new PhysicalPoint(-700, 400), "DPI-aware negative-monitor center.");
    Check(WindowPositioner.Calculate(snapshot, monitor, WindowAnchor.BottomRight) == new PhysicalPoint(-400, 700), "Work area anchor.");
    var tray = new PhysicalRectangle(new(-1000, 0), new(20, 20));
    Check(WindowPositioner.Calculate(snapshot, monitor, WindowAnchor.AboveTrayCenter, tray) == new PhysicalPoint(-1000, 100), "Tray placement constrained to work area.");
    Throws<NotSupportedException>(() => WindowPositioner.Calculate(snapshot with { Position = null }, monitor, WindowAnchor.Center));
    Throws<ArgumentException>(() => WindowPositioner.Calculate(snapshot, monitor, WindowAnchor.AboveTrayLeft));
    Console.WriteLine("PASS work-area/DPI/tray anchors, negative coordinates, compositor limitations");
}

static void WindowPersistence()
{
    using var fixture = new TemporaryFiles();
    using var files = new ScopedFileSystem(fixture.Root, FilePermissions.Read | FilePermissions.Write);
    var store = new WindowStateStore(files);
    var backend = new UtilityBackend();
    var builder = DesktopApplication.CreateBuilder(backend);
    builder.ExitOnLastWindowClose = false;
    using var app = builder.Build();
    app.Run(async session =>
    {
        var window = await session.CreateWindowAsync(new WindowOptions());
        var tracker = await store.TrackAsync(window);
        await session.Dispatcher.InvokeAsync(() => { backend.Change(Snapshot() with { Position = new(-850, 180), ClientSize = new(450, 350) }); return true; });
        await tracker.SaveAsync();
        await session.Dispatcher.InvokeAsync(() => { backend.Change(Snapshot() with { State = WindowState.Maximized, ClientSize = new(1000, 800) }); return true; });
        await tracker.SaveAsync();
        var saved = (await store.LoadAsync("main"))!;
        Check(saved.NormalClientSize == new LogicalSize(450, 350) && saved.NormalPosition == new PhysicalPoint(-850, 180) && saved.State == WindowState.Maximized,
            "Maximized events must preserve normal bounds.");
        var restored = await store.RestoreAsync(window, [Monitor()]);
        Check(restored.Found && restored.Unavailable == WindowStateFields.None && backend.Snapshot.State == WindowState.Maximized,
            "Restore size/position/state through typed window APIs.");
        await store.SaveAsync("main", saved with { NormalPosition = new(90000, 90000) });
        var offscreen = await store.RestoreAsync(window, [Monitor()], WindowStateFields.Position);
        Check(offscreen.Applied == WindowStateFields.None && offscreen.Unavailable == WindowStateFields.Position,
            "Missing-monitor positions must not move a window offscreen.");
        backend.Capabilities = WindowCapabilities.None;
        var unsupported = await store.RestoreAsync(window, [Monitor()], WindowStateFields.Decorations | WindowStateFields.Visibility);
        Check(unsupported.Applied == WindowStateFields.None && unsupported.Unavailable != WindowStateFields.None,
            "Missing backend capabilities must remain explicit.");
        await session.Dispatcher.InvokeAsync(() =>
        {
            backend.Change(Snapshot() with { ClientSize = new(777, 555), Position = new(-750, 200) });
            backend.Change(Snapshot() with { State = WindowState.Maximized });
            backend.CloseAsync().GetAwaiter().GetResult();
            return true;
        });
        await tracker.SaveAsync();
        var closed = (await store.LoadAsync("main"))!;
        Check(window.IsClosed && closed.NormalClientSize == new LogicalSize(777, 555) && closed.NormalPosition == new PhysicalPoint(-750, 200),
            "Native normal snapshots survive deferred notification cleanup on close.");
        await Task.WhenAll(tracker.DisposeAsync().AsTask(), tracker.DisposeAsync().AsTask());
        await ThrowsAsync<ObjectDisposedException>(() => tracker.SaveAsync());
        await session.StopAsync();
    });
    store.DisposeAsync().AsTask().GetAwaiter().GetResult();
    Console.WriteLine("PASS explicit window tracking, normal-bounds retention, restore, offscreen rejection and capability reporting");
}

static async Task AssetTransport()
{
    var bundle = AssetBundle.FromFiles([new("index.html", "synthetic-asset"u8.ToArray(), "text/html"), new("data.txt", "abcdef"u8.ToArray())]);
    var calls = 0;
    await using var server = new LoopbackAssetServer((request, cancellation) =>
    {
        calls++;
        return bundle.HandleAsync(request, cancellation);
    }, new Uri("https://netwiv.localhost/"));
    using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
    Check(await client.GetStringAsync(server.BaseUri) == "synthetic-asset", "Loopback GET serves immutable assets.");
    using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, server.BaseUri));
    Check(head.Content.Headers.ContentLength == 15 && (await head.Content.ReadAsByteArrayAsync()).Length == 0, "HEAD representation length and empty transfer.");
    using var range = new HttpRequestMessage(HttpMethod.Get, new Uri(server.BaseUri, "data.txt"));
    range.Headers.Range = new(1, 3);
    using var ranged = await client.SendAsync(range);
    Check(ranged.StatusCode == HttpStatusCode.PartialContent && await ranged.Content.ReadAsStringAsync() == "bcd", "Range headers reach asset service.");
    var beforeDenied = calls;
    foreach (var request in new[]
    {
        "GET / HTTP/1.1\r\nHost: hostile.example\r\n\r\n",
        "GET / HTTP/1.1\r\nHost: " + server.BaseUri.Authority + "\r\nOrigin: https://hostile.example\r\n\r\n",
        "GET //hostile.example/ HTTP/1.1\r\nHost: " + server.BaseUri.Authority + "\r\n\r\n",
        "GET http://hostile.example/ HTTP/1.1\r\nHost: " + server.BaseUri.Authority + "\r\n\r\n",
        "GET / HTTP/1.1\r\nHost: " + server.BaseUri.Authority + "\r\nHost: " + server.BaseUri.Authority + "\r\n\r\n",
        "GET /%2fdata.txt HTTP/1.1\r\nHost: " + server.BaseUri.Authority + "\r\n\r\n",
        "GET /%2e%2e/data.txt HTTP/1.1\r\nHost: " + server.BaseUri.Authority + "\r\n\r\n",
        "GET / HTTP/1.1\r\nHost: " + server.BaseUri.Authority + "\r\nContent-Length: 1\r\n\r\nx",
        "POST / HTTP/1.1\r\nHost: " + server.BaseUri.Authority + "\r\n\r\n"
    })
    {
        var response = await RawRequest(server.BaseUri.Port, request);
        Check(response.StartsWith("HTTP/1.1 4", StringComparison.Ordinal), "Host, origin, target, encoding, body and method rejection.");
    }
    Check(calls == beforeDenied, "Denied HTTP requests cannot reach the resource handler.");
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var drained = false;
    var activeHandlers = 0;
    var draining = new LoopbackAssetServer(async (_, cancellation) =>
    {
        Interlocked.Increment(ref activeHandlers);
        entered.SetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellation); }
        finally { drained = true; }
        throw new Exception("Unreachable");
    }, new Uri("netwiv://app/"), maximumClients: 1);
    var waiting = client.GetAsync(draining.BaseUri);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    // The server closes a saturated connection at once. HttpClient can then report the raw socket error.
    var refused = false;
    try { using var rejected = await client.GetAsync(draining.BaseUri).WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (Exception exception) when (exception is HttpRequestException or SocketException) { refused = true; }
    Check(refused, "A saturated server refuses another client.");
    Check(activeHandlers == 1, "Saturated clients must not start unbounded handler work.");
    await draining.DisposeAsync();
    try { await waiting; } catch (HttpRequestException) { }
    Check(drained && draining.Completion.IsCompleted, "Disposal cancels and drains accepted asset work.");
    await using var invalidResponse = new LoopbackAssetServer((_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/plain", "oversized"u8.ToArray())),
        new Uri("netwiv://app/"), maximumResponseBytes: 4);
    using var invalid = await client.GetAsync(invalidResponse.BaseUri);
    Check(invalid.StatusCode == HttpStatusCode.InternalServerError, "Oversized handler responses cannot bypass the response bound.");
    Console.WriteLine("PASS loopback GET/HEAD/range, hostile Host/Origin, unsafe targets/body/method denial and cancellation drain");
}

static async Task<string> RawRequest(int port, string request)
{
    using var client = new TcpClient();
    await client.ConnectAsync(IPAddress.Loopback, port);
    await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request));
    using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
    return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)) ?? "";
}
static DesktopMonitor Monitor() => new("synthetic", new(-1000, 0), new(1000, 1000), new(-1000, 100), new(1000, 800), 1, true);
static WindowSnapshot Snapshot() => new(new(-900, 150), new(520, 440), new(500, 400), 1, WindowState.Normal, true, true, true, true, false, true);
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Throws<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }

sealed class TemporaryFiles : IDisposable
{
    public string Root { get; } = NetWiv.Desktop.Testing.TestTemporaryDirectory.Create("netwiv-utilities-");
    public void Dispose() => Directory.Delete(Root, true);
}

sealed class UtilityBackend : IDesktopBackend, IWindowHost, IWebViewHost, IWindowFeaturesHost
{
    private WebViewCallbacks callbacks = null!;
    private readonly AutoResetEvent wake = new(false);
    private volatile bool stop;
    public WindowSnapshot Snapshot { get; private set; } = new(new(-900, 150), new(520, 440), new(500, 400), 1, WindowState.Normal, true, true, true, true, false, true);
    public WindowCapabilities Capabilities { get; set; } = WindowCapabilities.Position | WindowCapabilities.Maximize | WindowCapabilities.Fullscreen | WindowCapabilities.Visibility | WindowCapabilities.Decorations;
    public IWebViewHost WebView => this;
    public void Run(DesktopBackendContext context)
    {
        var dispatcher = new QueuedUiDispatcher(() => wake.Set());
        context.Start(dispatcher, new Uri("https://netwiv.localhost/"));
        while (!stop)
        {
            if (!wake.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("No UI wake or stop request.");
            dispatcher.Drain();
        }
        context.Stopping();
    }
    public void RequestStop() { stop = true; wake.Set(); }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default)
    { this.callbacks = callbacks; callbacks.CommitDocument(new Uri("https://netwiv.localhost/"), "synthetic-utility-nonce"); return ValueTask.FromResult<IWindowHost>(this); }
    public void Change(WindowSnapshot snapshot) { Snapshot = snapshot; callbacks.WindowChanged?.Invoke(new(WindowEventKind.GeometryChanged, snapshot)); }
    public ValueTask<WindowSnapshot> GetSnapshotAsync() => ValueTask.FromResult(Snapshot);
    public ValueTask SetClientSizeAsync(LogicalSize size) { Change(Snapshot with { ClientSize = size }); return ValueTask.CompletedTask; }
    public ValueTask SetPositionAsync(PhysicalPoint position) { Change(Snapshot with { Position = position }); return ValueTask.CompletedTask; }
    public ValueTask SetStateAsync(WindowState state) { Change(Snapshot with { State = state }); return ValueTask.CompletedTask; }
    public ValueTask SetVisibleAsync(bool visible) => ValueTask.CompletedTask;
    public ValueTask SetDecorationsAsync(bool decorated) => ValueTask.CompletedTask;
    public ValueTask SetResizableAsync(bool resizable) => ValueTask.CompletedTask;
    public ValueTask SetAlwaysOnTopAsync(bool alwaysOnTop) => ValueTask.CompletedTask;
    public ValueTask SetEnabledAsync(bool enabled) => ValueTask.CompletedTask;
    public ValueTask CenterAsync() => ValueTask.CompletedTask;
    public ValueTask SetEffectsAsync(WindowEffect effect) => ValueTask.CompletedTask;
    public ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints) => ValueTask.CompletedTask;
    public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
    public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script) => ValueTask.CompletedTask;
    public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
    public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask CloseAsync() { callbacks.Closed(); return ValueTask.CompletedTask; }
}
