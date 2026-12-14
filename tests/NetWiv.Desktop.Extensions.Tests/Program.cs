using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;
using NetWiv.Desktop.Extensions;

if (args is ["--child-echo", var argument])
{
    Console.Write(argument);
    Console.Error.Write("synthetic-error");
    return 7;
}
if (args is ["--child-eof"])
{
    await Console.In.ReadToEndAsync();
    Console.Write("eof");
    return 0;
}
if (args is ["--child-wait"])
{
    await Task.Delay(Timeout.Infinite);
    return 0;
}
if (args is ["--child-overflow"])
{
    Console.Write(new string('x', 8192));
    return 0;
}

var checks = new (string Name, Func<Task> Run)[]
{
    ("filesystem bounds, atomic replacement and explicit rights", FileScope),
    ("filesystem rejects root traversal and links", FileLinks),
    ("watch events and owner cancellation are bounded", Watch),
    ("watch callback errors, queue overflow and consumer retirement are terminal", WatchTermination),
    ("guest watch cancellation and navigation retire native watchers", WatchGuestLifetime),
    ("JSON store serializes mutations and preserves failed snapshots", Store),
    ("HTTP bounds bodies and denies ungranted redirects", HttpBounds),
    ("HTTP strips credentials on approved cross-origin redirect", HttpRedirect),
    ("HTTP timeout covers stalled response body", HttpTimeout),
    ("HTTP owned responses expose headers and incremental bounded bodies", HttpStreaming),
    ("HTTP response cleanup covers EOF, cancellation and consumer pauses", HttpResponseLifetime),
    ("HTTP guest streaming retains ownership through credit, cancellation and navigation", HttpGuestStreaming),
    ("WebSocket fragmented messages and size limits", Socket),
    ("WebSocket redirects cannot contact another origin", SocketRedirect),
    ("process arguments, nonzero exit and closed input", Processes),
    ("owned process cancellation and output limits", ProcessLifetime),
    ("SQLite parameters, readonly policy and transaction rollback", Sqlite),
    ("SQLite migration history integrity and rollback", SqliteMigrations),
    ("SQLite cancellation and bounded results preserve connection", SqliteLimits),
    ("static singleton services detect cycles and dispose once", Services),
    ("plugin lifecycle rolls back partial start in reverse", Plugins),
    ("CLI schema, explicit logging and app directories", UtilityServices),
    ("OS API and granted guest results match direct authority without disclosing values", OperatingSystemInformation),
    ("portable guest bindings preserve scope, permissions and Int64", GuestBindings),
    ("opener validates URI scheme and scoped files before submission", Opener),
    ("network and store guest bindings own document resources", NetworkGuestBindings),
    ("filesystem metadata, recursive operations and open handles", FileOperations),
    ("shared stores autosave, retain failed snapshots and flush final release", SharedStores),
    ("document resource handles are revoked across navigation", HandleGuestBindings),
    ("selected logging outputs bound file rotations", LogOutputs),
    ("CLI subcommands inherit explicit options", CommandArguments),
    ("concurrent singleton disposal awaits the same cleanup", ConcurrentServiceDisposal),
    ("socket publication accounting denies over-limit admissions", SocketAdmission),
    ("synchronous file disposal does not depend on a UI context", SynchronousFileDisposal),
    ("concurrent process service disposal shares owned child completion", ConcurrentProcessDisposal),
    ("host file grants deny subtrees and revoke retained handles and watches", DynamicFilePolicy),
    ("destructive admissions after policy revocation cannot mutate files", FilePolicyAdmission),
    ("file transfers stream bounded bytes with progress and atomic cancellation", FileTransfers),
    ("guest file transfers carry progress without file bytes in JSON", FileTransferGuests)
};
foreach (var check in checks)
{
    await check.Run();
    Console.WriteLine("PASS " + check.Name);
}
Console.WriteLine($"PASS {checks.Length} desktop extension checks");
return 0;

static async Task FileScope()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write, maximumBytes: 8);
    await files.WriteAsync("sample.bin", new byte[] { 1, 2, 3 });
    Check((await files.ReadAsync("sample.bin")).SequenceEqual(new byte[] { 1, 2, 3 }), "Read did not return the written bytes.");
    await files.WriteAsync("sample.bin", new byte[] { 4 });
    Check((await files.ReadAsync("sample.bin")).SequenceEqual(new byte[] { 4 }), "Atomic replacement retained old bytes.");
    await ThrowsAsync<IOException>(() => files.WriteAsync("sample.bin", new byte[9]));
    Check((await files.ReadAsync("sample.bin")).SequenceEqual(new byte[] { 4 }), "Rejected write changed the snapshot.");
    await File.WriteAllBytesAsync(System.IO.Path.Combine(temporary.Path, "large.bin"), new byte[9]);
    await ThrowsAsync<IOException>(() => files.ReadAsync("large.bin"));
    using var read = new ScopedFileSystem(temporary.Path, FilePermissions.Read);
    await ThrowsAsync<UnauthorizedAccessException>(() => read.WriteAsync("sample.bin", new byte[] { 0 }));
    Throws<UnauthorizedAccessException>(() => read.Watch());
    Check(files.Enumerate().Count == 2, "Temporary atomic files survived.");
    files.CreateDirectory("folder");
    files.MoveFile("sample.bin", "folder/moved.bin");
    files.DeleteFile("folder/moved.bin");
    files.DeleteDirectory("folder");
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await ThrowsAsync<OperationCanceledException>(() => files.WriteAsync("cancelled.bin", new byte[] { 1 }, cancelled.Token));
    Check(!File.Exists(System.IO.Path.Combine(temporary.Path, "cancelled.bin")), "Cancelled mutation created a file.");
}

static async Task FileLinks()
{
    using var temporary = new TempDirectory();
    using var outside = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    foreach (var path in new[] { "../outside", "folder/../../outside", "/absolute", "C:drive", "file:stream" })
        await ThrowsAsync<UnauthorizedAccessException>(() => files.ReadAsync(path));
    Throws<UnauthorizedAccessException>(() => files.DeleteDirectory("."));
    try
    {
        Directory.CreateSymbolicLink(System.IO.Path.Combine(temporary.Path, "link"), outside.Path);
    }
    catch (Exception error) when (error is UnauthorizedAccessException or PlatformNotSupportedException)
    {
        Console.WriteLine("SKIP symlink creation is unavailable on this host");
        return;
    }
    await ThrowsAsync<UnauthorizedAccessException>(() => files.WriteAsync("link/escape.bin", new byte[] { 1 }));
    Throws<UnauthorizedAccessException>(() => files.Enumerate());
    Directory.Delete(System.IO.Path.Combine(temporary.Path, "link"));
}

static async Task Watch()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch);
    using var watch = files.Watch(capacity: 128);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    await using var reader = watch.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
    var path = System.IO.Path.Combine(temporary.Path, "watch.bin");
    var renamed = System.IO.Path.Combine(temporary.Path, "renamed.bin");
    var created = NextAsync(WatcherChangeTypes.Created, "watch.bin");
    await File.WriteAllBytesAsync(path, new byte[] { 1 });
    await created;
    var changed = NextAsync(WatcherChangeTypes.Changed, "watch.bin");
    await File.AppendAllTextAsync(path, "synthetic");
    await changed;
    var content = await File.ReadAllBytesAsync(path);
    Check(content.Length == 10 && content[0] == 1 && Encoding.UTF8.GetString(content.AsSpan(1)) == "synthetic", "The observed file mutation did not preserve its synthetic data.");
    var moved = NextAsync(WatcherChangeTypes.Renamed, "renamed.bin");
    File.Move(path, renamed);
    Check((await moved).PreviousPath == "watch.bin", "A real rename event lost its previous relative path.");
    var deleted = NextAsync(WatcherChangeTypes.Deleted, "renamed.bin");
    File.Delete(renamed);
    await deleted;
    files.Dispose();
    while (await reader.MoveNextAsync()) { }

    async Task<FileChange> NextAsync(WatcherChangeTypes kind, string expectedPath)
    {
        while (await reader.MoveNextAsync().AsTask().WaitAsync(timeout.Token))
        {
            var change = reader.Current;
            Check(!System.IO.Path.IsPathRooted(change.Path) && !change.Path.Split('/', '\\').Contains("..")
                && (change.PreviousPath is null || !System.IO.Path.IsPathRooted(change.PreviousPath) && !change.PreviousPath.Split('/', '\\').Contains("..")),
                "A native watch event disclosed an out-of-scope path.");
            if ((change.Kind & kind) != 0 && change.Path == expectedPath) return change;
        }
        throw new InvalidOperationException("A required real filesystem change was not delivered.");
    }
}

static async Task WatchTermination()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Watch);
    Throws<ArgumentOutOfRangeException>(() => files.Watch(capacity: 0));
    using (var watch = files.Watch(capacity: 1))
    {
        // Deterministic callback-adapter pressure, not a claim of an OS notification-buffer overflow.
        watch.Publish(WatcherChangeTypes.Created, System.IO.Path.Combine(temporary.Path, "queued.bin"), null);
        watch.Publish(WatcherChangeTypes.Changed, System.IO.Path.Combine(temporary.Path, "overflow.bin"), null);
        Check(files.ActiveWatchCount == 0, "The bounded queue overflow did not retire its native watcher.");
        await using var reader = watch.ReadAllAsync().GetAsyncEnumerator();
        Check(await reader.MoveNextAsync() && reader.Current.Path == "queued.bin", "Overflow lost the previously accepted bounded item.");
        await ThrowsAsync<IOException>(() => reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }
    using (var watch = files.Watch())
    {
        var failure = new IOException("synthetic watch callback failure");
        watch.Fail(failure);
        await using var reader = watch.ReadAllAsync().GetAsyncEnumerator();
        try { await reader.MoveNextAsync(); throw new InvalidOperationException("The injected watcher error reported success."); }
        catch (IOException error) { Check(ReferenceEquals(error, failure), "The native error adapter replaced the terminal failure."); }
        Check(files.ActiveWatchCount == 0, "A terminal callback error retained its native watcher.");
    }
    using (var watch = files.Watch())
    using (var cancellation = new CancellationTokenSource())
    {
        await using var reader = watch.ReadAllAsync(cancellation.Token).GetAsyncEnumerator();
        var waiting = reader.MoveNextAsync().AsTask();
        cancellation.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Check(files.ActiveWatchCount == 0, "Consumer cancellation retained its native watcher.");
    }
    using (var watch = files.Watch())
    {
        await using var reader = watch.ReadAllAsync().GetAsyncEnumerator();
        var waiting = reader.MoveNextAsync().AsTask();
        watch.Dispose();
        Check(!await waiting.WaitAsync(TimeSpan.FromSeconds(5)) && files.ActiveWatchCount == 0, "Explicit watch disposal did not end its pending read.");
    }
    using (var watch = files.Watch())
    {
        watch.Publish(WatcherChangeTypes.Created, System.IO.Path.Combine(temporary.Path, "early.bin"), null);
        await foreach (var change in watch.ReadAllAsync()) { Check(change.Path == "early.bin", "The early-return fixture changed its item."); break; }
        Check(files.ActiveWatchCount == 0, "Ending watch enumeration early retained its native watcher.");
    }
}

static Task WatchGuestLifetime()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch);
    var backend = new GuestBackend { InitialCredits = 1, AutoCredit = false };
    var builder = DesktopApplication.CreateBuilder(backend);
    var plugins = new DesktopPluginRegistry();
    plugins.Add(new FileSystemPlugin("files", files));
    plugins.Add(new FileSystemPlugin("denied", files));
    plugins.Install(builder);
    builder.Permissions.AllowLocal("files.watch");
    builder.Permissions.AllowLocal("denied.watch");
    builder.Permissions.DenyLocal("denied.watch");
    using var application = builder.Build();
    application.Run(async session =>
    {
        await session.CreateWindowAsync(new());
        var denied = (await backend.StreamAsync(session, "denied.watch", "{}")).Last();
        Check(!denied.GetProperty("ok").GetBoolean() && denied.GetProperty("error").GetProperty("code").GetString() == "permission_denied"
            && files.ActiveWatchCount == 0, "A denied watch started a native resource.");
        var escaped = await backend.StreamAsync(session, "files.watch", "{\"path\":\"../outside\"}");
        Check(!escaped.Last().GetProperty("ok").GetBoolean() && escaped.All(item => item.GetProperty("type").GetString() != "stream-item")
            && files.ActiveWatchCount == 0, "A guest watch selected an ungranted scope.");
        var item = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.StreamItemReceived = value => item.TrySetResult(value);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var receiving = backend.StreamAsync(session, "files.watch", "{}");
        await files.WaitForWatchCountAsync(1, guard.Token);
        await File.WriteAllTextAsync(System.IO.Path.Combine(temporary.Path, "guest.bin"), "synthetic");
        var first = await item.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var value = first.GetProperty("value");
        Check(value.GetProperty("kind").TryGetInt32(out _) && !System.IO.Path.IsPathRooted(value.GetProperty("path").GetString()!)
            && value.GetProperty("previousPath").ValueKind is JsonValueKind.Null or JsonValueKind.String, "The guest raw watch event changed its wire schema.");
        await backend.CancelAsync(session, first);
        var completed = await receiving;
        Check(!completed.Last().GetProperty("ok").GetBoolean() && completed.Last().GetProperty("error").GetProperty("code").GetString() == "cancelled"
            && completed.Count(entry => entry.GetProperty("type").GetString() == "stream-item") == 1 && files.ActiveWatchCount == 0,
            "Cancelling a credit-paused guest watch did not retire its native resource.");

        item = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigating = backend.StreamAsync(session, "files.watch", "{}");
        await files.WaitForWatchCountAsync(1, guard.Token);
        await File.WriteAllTextAsync(System.IO.Path.Combine(temporary.Path, "navigate.bin"), "synthetic");
        await item.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await backend.CommitNewDocumentAsync(session);
        await ThrowsAsync<OperationCanceledException>(() => navigating);
        await files.WaitForWatchCountAsync(0, guard.Token);
        await session.StopAsync();
    });
    return Task.CompletedTask;
}

static async Task Store()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    await using var store = new JsonStore<StoreState>(files, "state.json", TestJson.Default.StoreState, () => new(0));
    await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => store.UpdateAsync(value => new(value.Counter + 1))));
    Check((await store.LoadAsync()).Counter == 24, "Store lost concurrent updates.");
    await ThrowsAsync<InvalidOperationException>(() => store.UpdateAsync(_ => throw new InvalidOperationException()));
    Check((await store.LoadAsync()).Counter == 24, "Failed mutation changed the snapshot.");
    await files.WriteAsync("state.json", Encoding.UTF8.GetBytes("invalid-json"));
    await ThrowsAsync<System.Text.Json.JsonException>(() => store.LoadAsync());
}

static async Task HttpBounds()
{
    await using var destination = new LoopbackServer(async (request, stream, token) =>
    {
        if (request.StartsWith("GET /redirect ", StringComparison.Ordinal))
            await WriteAsync(stream, "HTTP/1.1 302 Found\r\nLocation: http://ungranted.invalid/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token);
        else await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello", token);
    });
    using var client = new ScopedHttpClient([destination.Origin], maximumBytes: 4);
    await ThrowsAsync<IOException>(() => client.SendAsync(HttpMethod.Get, destination.Origin));
    await ThrowsAsync<UnauthorizedAccessException>(() => client.SendAsync(HttpMethod.Get, new(destination.Origin, "/redirect")));
    await ThrowsAsync<UnauthorizedAccessException>(() => client.SendAsync(HttpMethod.Get, new("http://ungranted.invalid/")));
    await ThrowsAsync<IOException>(() => client.UploadAsync(HttpMethod.Post, destination.Origin, new MemoryStream(new byte[5])));
}

static async Task HttpRedirect()
{
    var authorized = false;
    await using var second = new LoopbackServer(async (request, stream, token) =>
    {
        authorized = request.Contains("Authorization:", StringComparison.OrdinalIgnoreCase);
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok", token);
    });
    await using var first = new LoopbackServer(async (_, stream, token) =>
        await WriteAsync(stream, $"HTTP/1.1 302 Found\r\nLocation: {second.Origin}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token));
    using var client = new ScopedHttpClient([first.Origin, second.Origin]);
    var result = await client.SendAsync(HttpMethod.Get, first.Origin, headers: new Dictionary<string, string> { ["Authorization"] = "Bearer synthetic" });
    Check(result.Status == HttpStatusCode.OK && Encoding.UTF8.GetString(result.Body) == "ok" && !authorized, "Redirect forwarded credentials or lost response.");
}

static async Task HttpTimeout()
{
    var prefix = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var server = new LoopbackServer(async (_, stream, token) =>
    {
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 3\r\nConnection: close\r\n\r\nx", token);
        prefix.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    });
    var deadline = new ManualDeadline();
    using var client = deadline.Client(server.Origin);
    var pending = client.SendAsync(HttpMethod.Get, server.Origin);
    await prefix.Task.WaitAsync(TimeSpan.FromSeconds(30));
    Check(!pending.IsCompleted, "An incomplete response body was accepted.");
    deadline.Expire();
    await ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(30)));
}

static async Task HttpStreaming()
{
    var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var server = new LoopbackServer(async (request, stream, token) =>
    {
        if (request.StartsWith("GET /incremental ", StringComparison.Ordinal))
        {
            await WriteAsync(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 4\r\nX-Synthetic: headers\r\nConnection: close\r\n\r\n", token);
            await first.Task.WaitAsync(token);
            await WriteAsync(stream, "ab", token);
            await last.Task.WaitAsync(token);
            await WriteAsync(stream, "cd", token);
        }
        else if (request.StartsWith("GET /declared ", StringComparison.Ordinal))
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\nabcde", token);
        else await WriteAsync(stream, "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nabcde", token);
    });
    using var client = new ScopedHttpClient([server.Origin], maximumBytes: 4);
    await using (var response = await client.SendStreamingAsync(HttpMethod.Get, new(server.Origin, "/incremental")).WaitAsync(TimeSpan.FromSeconds(5)))
    {
        Check(response.Status == HttpStatusCode.NotFound && response.Headers["X-Synthetic"].Single() == "headers", "Response headers/status waited for or discarded the error body.");
        first.SetResult();
        var buffer = new byte[4];
        await response.Body.ReadExactlyAsync(buffer.AsMemory(0, 2)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Check(Encoding.ASCII.GetString(buffer, 0, 2) == "ab", "The first response bytes waited for EOF.");
        last.SetResult();
        await response.Body.ReadExactlyAsync(buffer.AsMemory(0, 2));
        Check(Encoding.ASCII.GetString(buffer, 0, 2) == "cd" && await response.Body.ReadAsync(buffer) == 0
            && await response.Body.ReadAsync(buffer) == 0, "An exact-bound response did not reach stable EOF.");
        Throws<NotSupportedException>(() => response.Body.Seek(0, SeekOrigin.Begin));
    }
    await ThrowsAsync<IOException>(() => client.SendStreamingAsync(HttpMethod.Get, new(server.Origin, "/declared")));
    await using var unknown = await client.SendStreamingAsync(HttpMethod.Get, server.Origin);
    var prefix = new byte[2];
    await unknown.Body.ReadExactlyAsync(prefix);
    Check(Encoding.ASCII.GetString(prefix) == "ab", "The unknown-length response prefix changed.");
    await ThrowsAsync<IOException>(() => unknown.Body.CopyToAsync(new MemoryStream()));
    Throws<ObjectDisposedException>(() => unknown.Body.ReadByte());
}

static async Task HttpResponseLifetime()
{
    var eofSource = new ResponseProbeStream(new byte[] { 1, 2 });
    using (var operation = new CancellationTokenSource())
    await using (var response = new ScopedHttpResponse(new(HttpStatusCode.OK) { Content = new StreamContent(eofSource) }, new("https://synthetic.invalid/"), eofSource, 2, operation))
    {
        var buffer = new byte[2];
        Check(await response.Body.ReadAsync(Memory<byte>.Empty) == 0 && eofSource.ReadCalls == 0, "A zero-length read consumed the response.");
        Check(await response.Body.ReadAsync(buffer) == 2 && !eofSource.WasDisposed, "The response was released before producer termination.");
        Check(await response.Body.ReadAsync(buffer) == 0 && eofSource.WasDisposed, "EOF retained the native response.");
    }
    var earlySource = new ResponseProbeStream(new byte[] { 1, 2, 3 });
    using (var operation = new CancellationTokenSource())
    {
        var response = new ScopedHttpResponse(new(HttpStatusCode.OK) { Content = new StreamContent(earlySource) }, new("https://synthetic.invalid/"), earlySource, 3, operation);
        await response.Body.DisposeAsync();
        response.Dispose();
        Check(earlySource.WasDisposed && earlySource.ReadCalls == 0, "An unread disposed response retained its transport.");
    }
    var idleClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var ownerClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var server = new LoopbackServer(async (request, stream, token) =>
    {
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 3\r\nConnection: close\r\n\r\nx", token);
        await ResponseDisconnected(stream, request.StartsWith("GET /idle ", StringComparison.Ordinal) ? idleClosed : ownerClosed, token);
    });
    var deadline = new ManualDeadline();
    using (var client = deadline.Client(server.Origin))
    await using (var response = await client.SendStreamingAsync(HttpMethod.Get, new(server.Origin, "/idle")))
    {
        Check(!idleClosed.Task.IsCompleted, "Response closed before expiry.");
        deadline.Expire();
        await idleClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ThrowsAsync<OperationCanceledException>(() => response.Body.ReadAsync(new byte[1]).AsTask());
    }
    using (var client = new ScopedHttpClient([server.Origin]))
    await using (var response = await client.SendStreamingAsync(HttpMethod.Get, new(server.Origin, "/owned")))
    {
        Check(await response.Body.ReadAsync(new byte[1]) == 1, "The owned response lost its prefix.");
        var pending = response.Body.ReadAsync(new byte[1]).AsTask();
        client.Dispose();
        await ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await ownerClosed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

static async Task HttpGuestStreaming()
{
    var expected = new byte[65536];
    for (var i = 0; i < expected.Length; i++) expected[i] = (byte)(i % 251);
    var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var navigated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var server = new LoopbackServer(async (request, stream, token) =>
    {
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 65536\r\nConnection: close\r\n\r\n", token);
        if (request.StartsWith("GET /data ", StringComparison.Ordinal))
        {
            await first.Task.WaitAsync(token);
            await stream.WriteAsync(expected.AsMemory(0, 32768), token);
            await last.Task.WaitAsync(token);
            await stream.WriteAsync(expected.AsMemory(32768), token);
        }
        else await ResponseDisconnected(stream, request.StartsWith("GET /cancel ", StringComparison.Ordinal) ? cancelled : navigated, token);
    });
    var backend = new GuestBackend { InitialCredits = 1, AutoCredit = false };
    var builder = DesktopApplication.CreateBuilder(backend);
    var plugins = new DesktopPluginRegistry();
    plugins.Add(new HttpPlugin("http", new([server.Origin])));
    plugins.Install(builder);
    builder.Permissions.AllowLocal("http.send");
    using var application = builder.Build();
    application.Run(async session =>
    {
        await session.CreateWindowAsync(new());
        var headers = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var body = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.StreamItemReceived = item =>
        {
            if (item.GetProperty("value").GetProperty("kind").GetString() == "headers") headers.TrySetResult(item);
            else body.TrySetResult(item);
        };
        var receiving = backend.StreamAsync(session, "http.send", "{\"method\":\"GET\",\"destination\":\"" + new Uri(server.Origin, "/data") + "\"}");
        var headerItem = await headers.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!body.Task.IsCompleted, "Body advanced without a guest credit.");
        first.SetResult();
        await backend.CreditAsync(session, headerItem);
        var bodyItem = await body.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(bodyItem.GetProperty("value").GetProperty("data").GetBytesFromBase64().Length is > 0 and <= 32768 && !receiving.IsCompleted,
            "The first guest body item waited for EOF or exceeded the chunk bound.");
        last.SetResult();
        await backend.CreditAsync(session, bodyItem, resumeAutomatic: true);
        var complete = await receiving;
        Check(complete[^1].GetProperty("ok").GetBoolean(), "The HTTP stream ended with an error: " + complete[^1]);
        var received = complete.Where(item => item.TryGetProperty("value", out var value) && value.GetProperty("kind").GetString() == "body")
            .SelectMany(item => item.GetProperty("value").GetProperty("data").GetBytesFromBase64());
        Check(received.SequenceEqual(expected), "Incremental guest body bytes were dropped, duplicated or reordered.");

        backend.AutoCredit = false;
        headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelling = backend.StreamAsync(session, "http.send", "{\"method\":\"GET\",\"destination\":\"" + new Uri(server.Origin, "/cancel") + "\"}");
        var cancelItem = await headers.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await backend.CancelAsync(session, cancelItem);
        Check(!(await cancelling).Last().GetProperty("ok").GetBoolean(), "Cancelling a paused response reported success.");
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigating = backend.StreamAsync(session, "http.send", "{\"method\":\"GET\",\"destination\":\"" + new Uri(server.Origin, "/navigate") + "\"}");
        await headers.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await backend.CommitNewDocumentAsync(session);
        await navigated.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ThrowsAsync<OperationCanceledException>(() => navigating);
        await session.StopAsync();
    });
}

static async Task ResponseDisconnected(Stream stream, TaskCompletionSource closed, CancellationToken cancellation)
{
    try
    {
        if (await stream.ReadAsync(new byte[1], cancellation) != 0) throw new InvalidOperationException("Unexpected data after the synthetic GET request.");
    }
    catch (IOException) { } // Disposing an unread response may reset rather than gracefully close TCP.
    closed.TrySetResult();
}

static async Task Socket()
{
    await using var server = new LoopbackServer(async (request, stream, token) =>
    {
        await WebSocketHandshake(request, stream, token);
        await stream.WriteAsync(new byte[] { 0x01, 3, (byte)'h', (byte)'e', (byte)'l', 0x80, 2, (byte)'l', (byte)'o' }, token);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    });
    var origin = new UriBuilder(server.Origin) { Scheme = "ws" }.Uri;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await using var socket = await ScopedWebSocket.ConnectAsync([origin], origin, cancellation: timeout.Token);
    var message = await socket.ReceiveAsync(timeout.Token);
    Check(message.Type == WebSocketMessageType.Text && Encoding.UTF8.GetString(message.Data) == "hello", "Fragmented socket message was not reassembled.");
    await ThrowsAsync<IOException>(() => socket.SendAsync(new byte[1024 * 1024 + 1], WebSocketMessageType.Binary));
    await using var oversized = new LoopbackServer(async (request, stream, token) =>
    {
        await WebSocketHandshake(request, stream, token);
        await stream.WriteAsync(new byte[] { 0x82, 5, 1, 2, 3, 4, 5 }, token);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    });
    var otherOrigin = new UriBuilder(oversized.Origin) { Scheme = "ws" }.Uri;
    await using var bounded = await ScopedWebSocket.ConnectAsync([otherOrigin], otherOrigin, maximumMessageBytes: 4, cancellation: timeout.Token);
    await ThrowsAsync<IOException>(() => bounded.ReceiveAsync(timeout.Token));
}

static ProcessService CreateProcesses()
{
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The process path is unavailable.");
    var environment = new Dictionary<string, string>();
    if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
    {
        // The process policy deliberately starts with no inherited environment.
        // An apphost using a non-default runtime install needs this one explicit runtime setting.
        var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(System.IO.Path.DirectorySeparatorChar);
        var runtimeRoot = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(runtime)))!;
        environment.Add("DOTNET_ROOT", runtimeRoot);
    }
    return new(new Dictionary<string, AllowedProcess>
    {
        ["self"] = new(executable, AppContext.BaseDirectory, arguments => arguments is ["--child-echo", _] or ["--child-eof"] or ["--child-wait"] or ["--child-overflow"], environment)
    });
}

static async Task SocketRedirect()
{
    var contacted = 0;
    await using var destination = new LoopbackServer(async (request, stream, token) =>
    {
        Interlocked.Increment(ref contacted);
        await WebSocketHandshake(request, stream, token);
    });
    var target = new UriBuilder(destination.Origin) { Scheme = "ws" }.Uri;
    await using var source = new LoopbackServer(async (_, stream, token) =>
        await WriteAsync(stream, $"HTTP/1.1 302 Found\r\nLocation: {target}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token));
    var origin = new UriBuilder(source.Origin) { Scheme = "ws" }.Uri;
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await ThrowsAsync<WebSocketException>(() => ScopedWebSocket.ConnectAsync([origin], origin, cancellation: timeout.Token));
    Check(Volatile.Read(ref contacted) == 0, "A WebSocket redirect contacted an ungranted destination.");
}

static async Task Processes()
{
    await using var service = CreateProcesses();
    const string argument = "space \"quote\" ; $synthetic & text";
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var result = await service.RunAsync("self", ["--child-echo", argument], cancellation: timeout.Token);
    Check(result.ExitCode == 7 && Encoding.UTF8.GetString(result.StandardOutput) == argument && Encoding.UTF8.GetString(result.StandardError) == "synthetic-error", "Argument boundaries, streams or nonzero exit changed.");
    var eof = await service.RunAsync("self", ["--child-eof"], cancellation: timeout.Token);
    Check(eof.ExitCode == 0 && Encoding.UTF8.GetString(eof.StandardOutput) == "eof", "Noninteractive execution left input open.");
    Throws<UnauthorizedAccessException>(() => service.Start("self", ["--ungranted"]));
    Throws<UnauthorizedAccessException>(() => service.Start("ungranted", []));
}

static async Task ProcessLifetime()
{
    await using var service = CreateProcesses();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await using (var lease = service.Start("self", ["--child-wait"], cancellation: timeout.Token))
    {
        await lease.DisposeAsync().AsTask().WaitAsync(timeout.Token);
        await ThrowsAsync<OperationCanceledException>(async () => await lease.Completion);
    }
    await ThrowsAsync<Exception>(() => service.RunAsync("self", ["--child-overflow"], maximumOutputBytes: 16, cancellation: timeout.Token));
}

static async Task Sqlite()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    await using var database = await SqliteDatabase.OpenAsync(files, "database.sqlite");
    await database.ExecuteAsync(new("CREATE TABLE sample(id INTEGER PRIMARY KEY, text TEXT, blob BLOB)"));
    await database.ExecuteAsync(new("INSERT INTO sample(id,text,blob) VALUES(?1,?2,?3)", [SqliteValue.From(long.MaxValue), SqliteValue.From("synthetic\0text"), SqliteValue.From(Array.Empty<byte>())]));
    var rows = await database.QueryAsync(new("SELECT id,text,blob FROM sample"));
    Check(rows.Count == 1 && rows[0]["id"].Integer == long.MaxValue && rows[0]["text"].Text == "synthetic\0text" && rows[0]["blob"].Blob is { Length: 0 }, "SQLite typed values changed.");
    await ThrowsAsync<InvalidOperationException>(() => database.QueryAsync(new("DELETE FROM sample")));
    await ThrowsAsync<InvalidOperationException>(() => database.ExecuteAsync(new("ATTACH DATABASE ':memory:' AS ungranted")));
    await ThrowsAsync<ArgumentException>(() => database.ExecuteAsync(new("SELECT 1; SELECT 2")));
    await ThrowsAsync<ArgumentException>(() => database.ExecuteAsync(new("SELECT ?1")));
    await ThrowsAsync<InvalidOperationException>(() => database.ExecuteTransactionAsync([
        new("INSERT INTO sample(id) VALUES(2)"), new("INSERT INTO missing VALUES(1)") ]));
    Check((await database.QueryAsync(new("SELECT count(*) AS count FROM sample")))[0]["count"].Integer == 1, "Failed transaction committed partial changes.");
}

static async Task SqliteMigrations()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    await using var database = await SqliteDatabase.OpenAsync(files, "migrations.sqlite");
    SqliteMigration[] migrations = [new(1, "create", "CREATE TABLE data(value TEXT); INSERT INTO data VALUES('synthetic');")];
    await database.ApplyMigrationsAsync(migrations);
    await database.ApplyMigrationsAsync(migrations);
    Check((await database.QueryAsync(new("SELECT count(*) AS count FROM data")))[0]["count"].Integer == 1, "Migration reapplied.");
    await ThrowsAsync<InvalidOperationException>(() => database.ApplyMigrationsAsync([new(1, "changed", migrations[0].Sql)]));
    await ThrowsAsync<InvalidOperationException>(() => database.ApplyMigrationsAsync([migrations[0], new(2, "bad", "CREATE TABLE rolled_back(id INTEGER); COMMIT;")]));
    Check((await database.QueryAsync(new("SELECT count(*) AS count FROM sqlite_master WHERE name='rolled_back'")))[0]["count"].Integer == 0, "Failed migration escaped rollback.");
    foreach (var table in new[] { "__netwiv_migrations", "__appweb_migrations" })
    {
        Check((await database.QueryAsync(new($"SELECT count(*) AS count FROM {table}")))[0]["count"].Integer == 1,
            "Both publication modes must see the same applied history.");
        await ThrowsAsync<InvalidOperationException>(() => database.ExecuteAsync(new($"DELETE FROM {table}")));
    }
    await database.ApplyMigrationsAsync([migrations[0], new(2, "append", "INSERT INTO data VALUES('second');")]);
    Check((await database.QueryAsync(new("SELECT count(*) AS count FROM data")))[0]["count"].Integer == 2,
        "A new migration should run once after a rolled-back attempt.");
}

static async Task SqliteLimits()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    await using var database = await SqliteDatabase.OpenAsync(files, "limits.sqlite", maximumRows: 2);
    await ThrowsAsync<IOException>(() => database.QueryAsync(new("SELECT 1 AS value UNION ALL SELECT 2 UNION ALL SELECT 3")));
    using var cancellation = new CancellationTokenSource();
    using (new SqliteProgress(database.NativeHandle, cancellation))
        await ThrowsAsync<OperationCanceledException>(() => database.QueryAsync(new("WITH RECURSIVE sequence(value) AS (SELECT 0 UNION ALL SELECT value+1 FROM sequence WHERE value<1000) SELECT sum(value) AS sum FROM sequence"), cancellation.Token));
    Check((await database.QueryAsync(new("SELECT 42 AS value")))[0]["value"].Integer == 42, "Cancelled query poisoned the connection.");
}

static async Task Services()
{
    var events = new List<string>();
    var registry = new DesktopPluginRegistry();
    registry.Add(new TestPlugin("services", events, registration =>
    {
        registration.Services.AddSingleton<OwnedService>(_ => new(events));
        registration.Services.AddSingleton<ServiceCycle>(provider => provider.GetRequired<ServiceCycle>());
    }));
    var builder = DesktopApplication.CreateBuilder(new NeverBackend());
    await using var host = registry.Install(builder);
    Check(ReferenceEquals(host.Services.GetRequired<OwnedService>(), host.Services.GetRequired<OwnedService>()), "Singleton was recreated.");
    Throws<InvalidOperationException>(() => host.Services.GetRequired<ServiceCycle>());
    await host.DisposeAsync();
    Check(events.Count(item => item == "disposed") == 1, "Service ownership disposed more than once.");
    Throws<ObjectDisposedException>(() => host.Services.GetRequired<OwnedService>());
}

static async Task Plugins()
{
    var events = new List<string>();
    var registry = new DesktopPluginRegistry();
    registry.Add(new TestPlugin("first", events));
    registry.Add(new TestPlugin("second", events, failStart: true));
    Throws<ArgumentException>(() => registry.Add(new TestPlugin("first", events)));
    var backend = new LifecycleBackend();
    var builder = DesktopApplication.CreateBuilder(backend);
    await using var host = registry.Install(builder);
    using var application = builder.Build();
    Throws<InvalidOperationException>(() => application.Run(_ => ValueTask.CompletedTask));
    Check(events.SequenceEqual(new[] { "start first", "start second", "stop second", "stop first" }), "Partial startup did not unwind in reverse.");
    Throws<InvalidOperationException>(() => registry.Add(new TestPlugin("third", events)));
}

static Task UtilityServices()
{
    var parsed = CliArguments.Parse(["--name=value", "--flag", "--", "--positional"], [new("name", true), new("flag")]);
    Check(parsed.Options["name"][0] == "value" && parsed.Positionals[0] == "--positional", "CLI argument model changed.");
    Throws<ArgumentException>(() => CliArguments.Parse(["--unknown"], []));
    Throws<ArgumentException>(() => CliArguments.Parse(["--name"], [new("name", true)]));
    Throws<ArgumentException>(() => CliArguments.Parse(["--flag", "--flag"], [new("flag")]));
    var entries = new List<DesktopLogEntry>();
    var logger = new DesktopLogger(entries.Add);
    logger.Write(DesktopLogLevel.Debug, "test", "filtered");
    logger.Write(DesktopLogLevel.Information, "test", "synthetic");
    Check(entries.Count == 1 && entries[0].Message == "synthetic", "Explicit logger sink failed.");
    var directories = AppDirectories.Create("netwiv.synthetic", AppContext.BaseDirectory);
    Check(System.IO.Path.IsPathFullyQualified(directories.Data) && directories.Data.EndsWith("netwiv.synthetic", StringComparison.Ordinal), "App directories are not app-specific.");
    Throws<ArgumentException>(() => AppDirectories.Create("../escape", AppContext.BaseDirectory));
    return Task.CompletedTask;
}

static Task OperatingSystemInformation()
{
    var operatingSystem = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows) ? DesktopOperatingSystem.Windows
        : System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux) ? DesktopOperatingSystem.Linux
        : System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX) ? DesktopOperatingSystem.MacOS
        : throw new PlatformNotSupportedException("The OS information fixture requires a supported desktop platform.");
    var expected = new EnvironmentResult(operatingSystem.ToString(), System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
        Environment.Version.ToString(), Environment.NewLine, Environment.OSVersion.Version.ToString(),
        System.Globalization.CultureInfo.CurrentCulture.Name, System.Globalization.CultureInfo.CurrentUICulture.Name);
    Check(DesktopEnvironment.OperatingSystem == operatingSystem, "The direct OS platform result differs from the runtime authority.");
    Check(DesktopEnvironment.Architecture.ToString() == expected.Architecture, "The direct process architecture result differs from the runtime authority.");
    Check(DesktopEnvironment.RuntimeVersion.ToString() == expected.RuntimeVersion, "The direct runtime version differs from the runtime authority.");
    Check(DesktopEnvironment.NewLine == expected.NewLine, "The direct newline differs from the runtime authority.");
    Check(DesktopEnvironment.OSVersion.ToString() == expected.OSVersion, "The direct OS version differs from the runtime authority.");
    Check(DesktopEnvironment.Locale == expected.Locale, "The direct locale differs from the current culture authority.");
    Check(DesktopEnvironment.UILocale == expected.UILocale, "The direct UI locale differs from the current culture authority.");

    var backend = new GuestBackend();
    var builder = DesktopApplication.CreateBuilder(backend);
    var plugins = new DesktopPluginRegistry();
    foreach (var id in new[] { "os", "ungranted", "denied" })
        plugins.Add(new UtilityPlugin(id, new(_ => throw new InvalidOperationException("OS queries must not produce log entries.")), CliArguments.Parse([], [])));
    plugins.Install(builder);
    builder.Permissions.AllowLocal("os.environment");
    builder.Permissions.AllowLocal("denied.environment");
    builder.Permissions.DenyLocal("denied.environment");
    using var application = builder.Build();
    application.Run(async session =>
    {
        await session.CreateWindowAsync(new());
        foreach (var arguments in new[] { "{}", "{\"operatingSystem\":\"spoofed\",\"architecture\":\"spoofed\",\"scope\":\"guest-selected\"}" })
        {
            var result = await backend.CallAsync(session, "os.environment", arguments);
            Check(result.GetProperty("ok").GetBoolean(), "The granted OS endpoint failed.");
            var value = result.GetProperty("value");
            var names = value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();
            Check(names.SequenceEqual(new[] { "architecture", "locale", "newLine", "operatingSystem", "osVersion", "runtimeVersion", "uiLocale" }),
                "The guest OS result has missing or unexpected fields.");
            Check(value.EnumerateObject().All(property => property.Value.ValueKind == JsonValueKind.String), "OS fields must retain their string wire types.");
            Check(value.Deserialize(ExtensionJson.Default.EnvironmentResult) == expected, "The typed guest OS result differs from the direct OS/runtime authority.");
        }
        foreach (var endpoint in new[] { "ungranted.environment", "denied.environment" })
        {
            var result = await backend.CallAsync(session, endpoint, "{}");
            Check(!result.GetProperty("ok").GetBoolean() && result.GetProperty("error").GetProperty("code").GetString() == "permission_denied"
                && !result.TryGetProperty("value", out _), "A denied OS query disclosed a result or bypassed permission precedence.");
        }
        foreach (var arguments in new[] { "[]", "1", "\"invalid\"" })
        {
            var result = await backend.CallAsync(session, "os.environment", arguments);
            Check(!result.GetProperty("ok").GetBoolean() && result.GetProperty("error").GetProperty("code").GetString() == "invalid_arguments"
                && !result.TryGetProperty("value", out _), "An invalid OS request disclosed a result or bypassed typed argument validation.");
        }
        var wrongKind = (await backend.StreamAsync(session, "os.environment", "{}")).Last();
        Check(!wrongKind.GetProperty("ok").GetBoolean() && wrongKind.GetProperty("error").GetProperty("code").GetString() == "invalid_endpoint_kind"
            && !wrongKind.TryGetProperty("value", out _), "The OS endpoint accepted a stream request.");
        await session.StopAsync();
    });
    return Task.CompletedTask;
}

static async Task WebSocketHandshake(string request, Stream stream, CancellationToken token)
{
    var key = request.Split("\r\n").Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
    var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
    await WriteAsync(stream, $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n", token);
}

static async Task FileOperations()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write, maximumBytes: 128);
    files.CreateDirectory("source/nested");
    await files.WriteAsync("source/one.bin", new byte[] { 1, 2, 3 });
    await files.WriteAsync("source/nested/two.bin", new byte[] { 4, 5 });
    Check(files.Stat("source/one.bin").Length == 3 && files.Size("source", recursive: true) == 5, "Filesystem size/stat failed.");
    Check(files.EnumerateRecursive("source").Count == 3, "Recursive traversal omitted entries.");
    await files.CopyDirectoryAsync("source", "copy");
    Check(files.Size("copy", recursive: true) == 5, "Recursive copy changed contents.");
    await ThrowsAsync<ArgumentException>(() => files.CopyDirectoryAsync("source", "source/nested/copy"));
    await ThrowsAsync<IOException>(() => files.CopyFileAsync("source/one.bin", "copy/one.bin"));
    await using (var handle = files.Open("copy/one.bin", FileMode.Open, FileAccess.ReadWrite))
    {
        Check((await handle.ReadAsync(2)).SequenceEqual(new byte[] { 1, 2 }), "Opened file read failed.");
        Check(await handle.SeekAsync(-1, SeekOrigin.Current) == 1, "Relative seek failed.");
        await handle.WriteAsync(new byte[] { 9 });
        await handle.SetLengthAsync(2);
        await handle.FlushAsync();
        Check(await handle.GetLengthAsync() == 2, "Opened file truncate failed.");
        await handle.SeekAsync(0, SeekOrigin.Begin);
        Check((await handle.ReadAsync(128)).Length == 2 && (await handle.ReadAsync(128)).Length == 0, "Bounded handle reads did not preserve short-read/EOF semantics.");
        await ThrowsAsync<IOException>(() => handle.SeekAsync(129, SeekOrigin.Begin));
    }
    Check((await files.ReadAsync("copy/one.bin")).SequenceEqual(new byte[] { 1, 9 }), "Handle mutation was not persisted.");
    await files.TruncateAsync("copy/one.bin", 1);
    using (var readOnly = new ScopedFileSystem(temporary.Path, FilePermissions.Read))
        Throws<UnauthorizedAccessException>(() => readOnly.Open("source/one.bin", FileMode.Create, FileAccess.Write));
    try
    {
        File.CreateSymbolicLink(System.IO.Path.Combine(temporary.Path, "link"), System.IO.Path.Combine(temporary.Path, "source", "one.bin"));
        Check(files.LStat("link").Kind == FileEntryKind.SymbolicLink, "lstat followed the leaf link.");
        Throws<UnauthorizedAccessException>(() => files.Stat("link"));
        File.Delete(System.IO.Path.Combine(temporary.Path, "link"));
    }
    catch (Exception error) when (error is UnauthorizedAccessException or PlatformNotSupportedException) { Console.WriteLine("SKIP extended lstat symlink creation is unavailable"); }
    files.DeleteRecursive("copy");
    Check(!Directory.Exists(System.IO.Path.Combine(temporary.Path, "copy")), "Recursive removal left its directory.");
    Throws<UnauthorizedAccessException>(() => files.DeleteRecursive("."));
}

static JsonElement Json(string text) { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
static async Task SharedStores()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    var interval = TimeSpan.FromMinutes(1);
    var clock = new ManualTick(interval);
    await using var stores = new SharedJsonStores(new Dictionary<string, SharedStoreDefinition>
    {
        ["settings"] = new(files, "state.json", Json("{\"initial\":1}"), interval),
        ["manual"] = new(files, "manual.json", Json("{}"))
    }) { Clock = clock };
    await using var first = await stores.OpenAsync("settings");
    await using var second = await stores.OpenAsync("settings");
    await first.SetAsync("value", Json("42"));
    Check((await second.SnapshotAsync()).GetProperty("value").GetInt32() == 42, "Shared handles did not share state.");
    Check((await first.StatusAsync()).Dirty && !File.Exists(Path.Combine(temporary.Path, "state.json")), "Saved before a tick.");
    var saved = first.NextAutosaveAsync();
    clock.Fire();
    await saved.WaitAsync(TimeSpan.FromSeconds(30));
    Check(!(await first.StatusAsync()).Dirty && File.Exists(System.IO.Path.Combine(temporary.Path, "state.json")), "Autosave did not flush its snapshot.");
    await first.DisposeAsync();
    await second.SetAsync("afterClose", Json("true"));
    await second.DisposeAsync();
    Check(Json(Encoding.UTF8.GetString(await files.ReadAsync("state.json"))).GetProperty("afterClose").GetBoolean(), "Final handle release did not flush.");
    await using var manual = await stores.OpenAsync("manual");
    await manual.SetAsync("keep", Json("1"));
    Directory.CreateDirectory(System.IO.Path.Combine(temporary.Path, "manual.json"));
    var failed = false;
    try { await manual.FlushAsync(); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed = true; }
    Check(failed, "A directory occupying the store file unexpectedly accepted the save.");
    Check((await manual.StatusAsync()).SaveFailed && (await manual.SnapshotAsync()).GetProperty("keep").GetInt32() == 1, "Failed save lost its snapshot or failure state.");
    Directory.Delete(System.IO.Path.Combine(temporary.Path, "manual.json"));
    await manual.FlushAsync();
    Check(!(await manual.StatusAsync()).SaveFailed, "Successful retry did not clear save failure.");
    await manual.ClearAsync();
    Check(!(await manual.SnapshotAsync()).EnumerateObject().Any(), "Store clear failed.");
    await ThrowsAsync<UnauthorizedAccessException>(() => stores.OpenAsync("ungranted"));
}

static Task HandleGuestBindings()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    var backend = new GuestBackend();
    var builder = DesktopApplication.CreateBuilder(backend);
    var registry = new DesktopPluginRegistry();
    registry.Add(new FileHandlePlugin("file", files));
    registry.Add(new SharedStorePlugin("store", new(new Dictionary<string, SharedStoreDefinition> { ["app"] = new(files, "settings.json", Json("{}")) })));
    registry.Install(builder);
    foreach (var endpoint in new[] { "file.open", "file.write", "file.seek", "file.read", "store.open", "store.set", "store.get" }) builder.Permissions.AllowLocal(endpoint);
    using var app = builder.Build();
    app.Run(async session =>
    {
        await session.CreateWindowAsync(new());
        var opened = await backend.CallAsync(session, "file.open", "{\"path\":\"opened.bin\",\"mode\":2,\"access\":3}");
        var fileToken = opened.GetProperty("value").GetProperty("token").GetString();
        await backend.CallAsync(session, "file.write", "{\"token\":\"" + fileToken + "\",\"data\":\"AQID\"}");
        await backend.CallAsync(session, "file.seek", "{\"token\":\"" + fileToken + "\",\"offset\":\"1\"}");
        var read = await backend.CallAsync(session, "file.read", "{\"token\":\"" + fileToken + "\",\"count\":2}");
        Check(read.GetProperty("value").GetString() == "AgM=", "Guest file handle did not preserve its position.");
        var store = await backend.CallAsync(session, "store.open", "{\"alias\":\"app\"}");
        var storeToken = store.GetProperty("value").GetProperty("token").GetString();
        await backend.CallAsync(session, "store.set", "{\"token\":\"" + storeToken + "\",\"key\":\"value\",\"value\":42}");
        await backend.CommitNewDocumentAsync(session);
        var staleFile = await backend.CallAsync(session, "file.read", "{\"token\":\"" + fileToken + "\",\"count\":1}");
        var staleStore = await backend.CallAsync(session, "store.get", "{\"token\":\"" + storeToken + "\",\"key\":\"value\"}");
        Check(!staleFile.GetProperty("ok").GetBoolean() && !staleStore.GetProperty("ok").GetBoolean(), "Navigation transferred document resource handles.");
        await session.StopAsync();
    });
    Check(Json(Encoding.UTF8.GetString(files.ReadAsync("settings.json").GetAwaiter().GetResult())).GetProperty("value").GetInt32() == 42, "Document release did not flush shared store.");
    return Task.CompletedTask;
}

static Task LogOutputs()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    using var output = new RotatingFileLogOutput(files, "app.log", maximumBytes: 256, retainedFiles: 2);
    var observed = 0;
    var logger = new DesktopLogger(DesktopLogOutputs.Combine(output.Write, _ => observed++));
    for (var index = 0; index < 12; index++) logger.Write(DesktopLogLevel.Information, "synthetic", new string('x', 70) + "\nline");
    var entries = files.Enumerate();
    Check(entries.Count == 3 && entries.All(entry => entry.Length <= 256) && observed == 12, "Rotation exceeded its byte/count limit or skipped an output.");
    Check(File.ReadAllText(System.IO.Path.Combine(temporary.Path, "app.log")).Contains("\\nline", StringComparison.Ordinal), "Embedded newlines forged log records.");
    var delivered = false;
    var mixed = DesktopLogOutputs.Combine(_ => throw new IOException("synthetic"), _ => delivered = true);
    Throws<AggregateException>(() => mixed(new(DateTimeOffset.UnixEpoch, DesktopLogLevel.Information, "test", "synthetic")));
    Check(delivered, "An output failure prevented another selected sink from receiving the entry.");
    return Task.CompletedTask;
}

static Task CommandArguments()
{
    var root = new CliCommand("app", [new("verbose")], [new("workspace", Commands: [new("add", [new("name", true)])])]);
    var parsed = CliArguments.ParseCommands(["--verbose", "workspace", "add", "--name=synthetic", "file"], root);
    Check(parsed.CommandPath.SequenceEqual(new[] { "workspace", "add" }) && parsed.Options["verbose"][0] == "true" && parsed.Options["name"][0] == "synthetic" && parsed.Positionals[0] == "file", "Subcommand schema lost options or positionals.");
    Throws<ArgumentException>(() => CliArguments.ParseCommands(["unknown"], root));
    return Task.CompletedTask;
}

static async Task ConcurrentServiceDisposal()
{
    var service = new SlowOwnedService();
    var registry = new DesktopPluginRegistry();
    registry.Add(new TestPlugin("slow", [], registration => registration.Services.AddSingleton(_ => service)));
    var builder = DesktopApplication.CreateBuilder(new NeverBackend());
    await using var host = registry.Install(builder);
    host.Services.GetRequired<SlowOwnedService>();
    var first = host.Services.DisposeAsync().AsTask();
    await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var second = host.Services.DisposeAsync().AsTask();
    Check(!second.IsCompleted, "Concurrent disposal returned before owned cleanup finished.");
    service.Release.SetResult();
    await Task.WhenAll(first, second);
}

static Task SocketAdmission()
{
    foreach (var (published, pending, limit, full) in new[]
    {
        (0, 0, 1, false), (1, 0, 1, true), (0, 1, 1, true),
        (1, 1, 1, true), (1, 1, 2, true), (1, 1, 3, false),
        (int.MaxValue, 1, int.MaxValue, true)
    })
        Check(WebSocketPlugin.CapacityReached(published, pending, limit) == full,
            $"Incorrect socket admission for {published} published, {pending} pending and limit {limit}.");
    return Task.CompletedTask;
}

static async Task SynchronousFileDisposal()
{
    using var temporary = new TempDirectory();
    var context = new RecordingContext();
    var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
            using (var direct = files.Open("direct.bin", FileMode.Create, FileAccess.Write))
                direct.WriteAsync(new byte[] { 1 }).GetAwaiter().GetResult();
            var retained = files.Open("scope.bin", FileMode.Create, FileAccess.Write);
            retained.WriteAsync(new byte[] { 2 }).GetAwaiter().GetResult();
            files.Dispose();
            retained.Dispose();
            using var exclusive = new FileStream(System.IO.Path.Combine(temporary.Path, "scope.bin"), FileMode.Open, FileAccess.Write, FileShare.None);
            finished.TrySetResult();
        }
        catch (Exception error) { finished.TrySetException(error); }
        finally { SynchronizationContext.SetSynchronizationContext(null); }
    }) { IsBackground = true };
    thread.Start();
    await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
    Check(thread.Join(TimeSpan.FromSeconds(5)), "The synthetic UI owner did not finish disposal.");
    Check(context.PostCount == 0, "File cleanup posted back to the UI context.");
}

static async Task ConcurrentProcessDisposal()
{
    await using var service = CreateProcesses();
    await using var child = service.Start("self", ["--child-wait"]);
    var first = service.DisposeAsync().AsTask();
    var second = service.DisposeAsync().AsTask();
    Check(ReferenceEquals(first, second), "Concurrent service disposal did not share its first owned cleanup completion.");
    await second.WaitAsync(TimeSpan.FromSeconds(10));
    Check(first.IsCompleted && child.Completion.IsCompleted, "Service shutdown returned while its owned child was running.");
}

static async Task DynamicFilePolicy()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.None);
    using (files.Allow("missing/child", FilePermissions.Write))
    {
        Throws<UnauthorizedAccessException>(() => files.CreateDirectory("missing/child"));
        Check(!Directory.Exists(System.IO.Path.Combine(temporary.Path, "missing")), "A narrow grant created an ungranted parent directory.");
    }
    using var grant = files.Allow("data", FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch);
    files.CreateDirectory("data");
    await files.WriteAsync("data/value.bin", new byte[] { 1, 2 });
    await using var original = files.Open("data/value.bin");
    using (files.Deny("data/value.bin", FilePermissions.Read))
    {
        await ThrowsAsync<UnauthorizedAccessException>(() => files.ReadAsync("data/value.bin"));
        var revoked = false;
        try { await original.ReadAsync(1); }
        catch (Exception error) when (error is UnauthorizedAccessException or ObjectDisposedException or OperationCanceledException) { revoked = true; }
        Check(revoked, "A retained read handle outlived a new denial.");
        Throws<UnauthorizedAccessException>(() => files.Enumerate("data"));
        await files.WriteAsync("data/value.bin", new byte[] { 3 });
    }
    Check((await files.ReadAsync("data/value.bin"))[0] == 3, "Removing a denial did not restore the remaining grant.");
    await using var retained = files.Open("data/value.bin");
    using var watch = files.Watch("data");
    await using var reader = watch.ReadAllAsync().GetAsyncEnumerator();
    var waiting = reader.MoveNextAsync().AsTask();
    grant.Dispose();
    Check(!await waiting.WaitAsync(TimeSpan.FromSeconds(5)), "Revoked watch remained active.");
    await ThrowsAsync<UnauthorizedAccessException>(() => files.ReadAsync("data/value.bin"));
    using var full = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    await ThrowsAsync<UnauthorizedAccessException>(() => full.WriteAsync(".", new byte[] { 1 }));
    using var narrowGrant = full.Allow("data/value.bin", FilePermissions.Read);
    using var broadDeny = full.Deny(".", FilePermissions.Read);
    await ThrowsAsync<UnauthorizedAccessException>(() => full.ReadAsync("data/value.bin"));
}

static async Task FilePolicyAdmission()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch);
    await files.WriteAsync("value.bin", new byte[] { 7, 8 });
    var resolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var contender = Task.Run(async () =>
    {
        // Previously resolved paths must not act as authority for a later destructive admission.
        files.Resolve("value.bin", FilePermissions.Write);
        files.Resolve(".", FilePermissions.Watch);
        resolved.SetResult();
        await proceed.Task;
        Throws<UnauthorizedAccessException>(() => files.Open("value.bin", FileMode.Create, FileAccess.Write));
        Throws<UnauthorizedAccessException>(() => files.Watch());
        Throws<UnauthorizedAccessException>(() => files.DeleteFile("value.bin"));
        Throws<UnauthorizedAccessException>(() => files.MoveFile("value.bin", "moved.bin"));
        await ThrowsAsync<UnauthorizedAccessException>(() => files.WriteAsync("value.bin", new byte[] { 9 }));
    });
    await resolved.Task;
    using var deniedWrite = files.Deny("value.bin", FilePermissions.Write);
    using var deniedWatch = files.Deny(".", FilePermissions.Watch);
    proceed.SetResult();
    await contender.WaitAsync(TimeSpan.FromSeconds(5));
    Check((await files.ReadAsync("value.bin")).SequenceEqual(new byte[] { 7, 8 }), "An admission after denial truncated or replaced the file.");
}

static LoopbackServer TransferServer(byte[] data, Action<byte[]> received) => new(async (request, stream, token) =>
{
    if (request.StartsWith("GET /data ", StringComparison.Ordinal))
    {
        await WriteAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n", token);
        await stream.WriteAsync(data, token);
    }
    else if (request.StartsWith("GET /oversize ", StringComparison.Ordinal))
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 300000\r\nConnection: close\r\n\r\n", token);
    else if (request.StartsWith("GET /stall ", StringComparison.Ordinal))
    {
        await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\nx", token);
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
    }
    else if (request.StartsWith("GET /redirect ", StringComparison.Ordinal))
        await WriteAsync(stream, "HTTP/1.1 302 Found\r\nLocation: http://ungranted.invalid/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token);
    else if (request.StartsWith("GET /missing ", StringComparison.Ordinal))
        await WriteAsync(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token);
    else
    {
        var declaration = request.Split("\r\n").Single(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        var length = int.Parse(declaration.Split(':', 2)[1].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        if (length > 262144) throw new IOException("The synthetic upload was unexpectedly large.");
        var bytes = new byte[length];
        try { await stream.ReadExactlyAsync(bytes, token); }
        catch (IOException) { return; } // A cancelled upload intentionally closes before its declared body is complete.
        if (request.StartsWith("POST /upload-redirect ", StringComparison.Ordinal))
            await WriteAsync(stream, "HTTP/1.1 307 Temporary Redirect\r\nLocation: /upload\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token);
        else
        {
            received(bytes);
            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok", token);
        }
    }
});

static async Task FileTransfers()
{
    var bytes = Enumerable.Range(0, 196608).Select(index => (byte)(index % 251)).ToArray();
    byte[] uploaded = [];
    await using var server = TransferServer(bytes, value => uploaded = value);
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write, maximumBytes: 262144);
    using var client = new ScopedHttpClient([server.Origin], maximumBytes: 262144);
    var progress = new List<TransferProgress>();
    ValueTask Observe(TransferProgress value, CancellationToken token) { token.ThrowIfCancellationRequested(); progress.Add(value); return ValueTask.CompletedTask; }
    var downloaded = await client.DownloadFileAsync(new(server.Origin, "/data"), files, "download.bin", Observe);
    Check(downloaded.Transferred == bytes.Length && (await files.ReadAsync("download.bin")).SequenceEqual(bytes)
        && progress.Count > 1 && progress[^1].Transferred == bytes.Length, "Streamed download or progress changed bytes.");
    progress.Clear();
    var sent = await client.UploadFileAsync(HttpMethod.Post, new(server.Origin, "/upload-redirect"), files, "download.bin", Observe);
    Check(sent.Transferred == bytes.Length && uploaded.SequenceEqual(bytes) && progress.Any(value => value.Attempt == 2), "Redirected upload did not reopen the bounded source.");
    await files.WriteAsync("stable.bin", new byte[] { 7, 8 });
    await ThrowsAsync<UnauthorizedAccessException>(() => client.DownloadFileAsync(new(server.Origin, "/data"), files, "."));
    await ThrowsAsync<IOException>(() => client.DownloadFileAsync(new(server.Origin, "/oversize"), files, "stable.bin"));
    await ThrowsAsync<HttpRequestException>(() => client.DownloadFileAsync(new(server.Origin, "/missing"), files, "stable.bin"));
    await ThrowsAsync<UnauthorizedAccessException>(() => client.DownloadFileAsync(new(server.Origin, "/redirect"), files, "stable.bin"));
    using (var cancellation = new CancellationTokenSource())
        await ThrowsAsync<OperationCanceledException>(() => client.DownloadFileAsync(new(server.Origin, "/data"), files, "stable.bin",
            (value, token) => { if (value.Transferred != 0) cancellation.Cancel(); return ValueTask.CompletedTask; }, cancellation: cancellation.Token));
    var deadline = new ManualDeadline();
    using (var stalled = deadline.Client(server.Origin))
    {
        var prefix = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = stalled.DownloadFileAsync(new(server.Origin, "/stall"), files, "stable.bin",
            (value, _) => { if (value.Transferred > 0) prefix.TrySetResult(); return ValueTask.CompletedTask; });
        await prefix.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Check(!download.IsCompleted, "Partial body committed before the deadline.");
        deadline.Expire();
        await ThrowsAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(30)));
    }
    using (var uploadCancellation = new CancellationTokenSource())
        await ThrowsAsync<OperationCanceledException>(() => client.UploadFileAsync(HttpMethod.Post, new(server.Origin, "/upload"), files, "download.bin",
            (value, token) => { if (value.Transferred != 0) uploadCancellation.Cancel(); return ValueTask.CompletedTask; }, cancellation: uploadCancellation.Token));
    using (var ownedClient = new ScopedHttpClient([server.Origin]))
    {
        var receiving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = ownedClient.DownloadFileAsync(new(server.Origin, "/stall"), files, "stable.bin",
            (value, token) => { if (value.Transferred != 0) receiving.TrySetResult(); return ValueTask.CompletedTask; });
        await receiving.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ownedClient.Dispose();
        await ThrowsAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }
    IDisposable? revoked = null;
    try
    {
        await ThrowsAsync<UnauthorizedAccessException>(() => client.DownloadFileAsync(new(server.Origin, "/data"), files, "stable.bin",
            (value, token) => { if (value.Transferred != 0) revoked ??= files.Deny("stable.bin", FilePermissions.Write); return ValueTask.CompletedTask; }));
    }
    finally { revoked?.Dispose(); }
    Check((await files.ReadAsync("stable.bin")).SequenceEqual(new byte[] { 7, 8 }) && files.Enumerate().All(entry => !entry.Name.StartsWith(".netwiv-", StringComparison.Ordinal)), "A failed transfer published partial data or retained staging files.");
}

static async Task FileTransferGuests()
{
    var bytes = new byte[] { 1, 2, 3, 4 };
    byte[] uploaded = [];
    await using var server = TransferServer(bytes, value => uploaded = value);
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    var backend = new GuestBackend();
    var builder = DesktopApplication.CreateBuilder(backend);
    var registry = new DesktopPluginRegistry();
    registry.Add(new FileTransferPlugin("transfer", new([server.Origin]), files));
    registry.Install(builder);
    builder.Permissions.AllowLocal("transfer.download");
    builder.Permissions.AllowLocal("transfer.upload");
    using var application = builder.Build();
    application.Run(async session =>
    {
        await session.CreateWindowAsync(new());
        var download = await backend.StreamAsync(session, "transfer.download", "{\"destination\":\"" + new Uri(server.Origin, "/data") + "\",\"path\":\"guest.bin\"}");
        Check(download.Any(item => item.TryGetProperty("value", out var value) && value.GetProperty("kind").GetString() == "complete" && value.GetProperty("transferred").GetString() == "4"), "Guest download did not deliver a lossless completion count.");
        var upload = await backend.StreamAsync(session, "transfer.upload", "{\"destination\":\"" + new Uri(server.Origin, "/upload") + "\",\"path\":\"guest.bin\"}");
        Check(upload.Any(item => item.TryGetProperty("value", out var value) && value.GetProperty("kind").GetString() == "complete") && uploaded.SequenceEqual(bytes), "Guest upload did not stream its scoped source.");
        var escape = await backend.StreamAsync(session, "transfer.download", "{\"destination\":\"" + new Uri(server.Origin, "/data") + "\",\"path\":\"../outside.bin\"}");
        Check(escape[^1].GetProperty("error").GetProperty("code").GetString() is not null, "A guest transfer escaped its file scope.");
        await session.StopAsync();
    });
}

static Task GuestBindings()
{
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch);
    var backend = new GuestBackend();
    var builder = DesktopApplication.CreateBuilder(backend);
    var plugins = new DesktopPluginRegistry();
    plugins.Add(new FileSystemPlugin("workspace", files));
    plugins.Add(new ProcessPlugin("tools", CreateProcesses()));
    plugins.Add(new SqlitePlugin("database", token => SqliteDatabase.OpenAsync(files, "guest.sqlite", cancellation: token), writable: true));
    plugins.Add(new UtilityPlugin("app", new(_ => { }), CliArguments.Parse(["synthetic"], [])));
    plugins.Install(builder);
    foreach (var endpoint in new[] { "workspace.write", "workspace.list", "workspace.read", "tools.output", "database.execute", "database.query", "app.arguments" })
        builder.Permissions.AllowLocal(endpoint);
    using var application = builder.Build();
    application.Run(async session =>
    {
        await session.CreateWindowAsync(new());
        var denied = await backend.CallAsync(session, "workspace.deleteFile", "{\"path\":\"sample.bin\"}");
        Check(!denied.GetProperty("ok").GetBoolean() && denied.GetProperty("error").GetProperty("code").GetString() == "permission_denied", "A plugin implicitly granted endpoint permission.");
        var write = await backend.CallAsync(session, "workspace.write", "{\"path\":\"sample.bin\",\"data\":\"AQID\"}");
        Check(write.GetProperty("ok").GetBoolean(), "The bound filesystem write failed.");
        var escape = await backend.CallAsync(session, "workspace.write", "{\"path\":\"../escape.bin\",\"data\":\"AA==\"}");
        Check(!escape.GetProperty("ok").GetBoolean(), "The guest chose a path outside its scope.");
        var list = await backend.CallAsync(session, "workspace.list", "{\"path\":\".\"}");
        Check(list.GetProperty("value").EnumerateArray().Any(entry => entry.GetProperty("name").GetString() == "sample.bin" && entry.GetProperty("length").GetString() == "3"), "File size was not a decimal string.");
        var read = await backend.StreamAsync(session, "workspace.read", "{\"path\":\"sample.bin\"}");
        Check(Convert.FromBase64String(read.First(item => item.GetProperty("type").GetString() == "stream-item").GetProperty("data").GetString()!).SequenceEqual(new byte[] { 1, 2, 3 }), "The binary endpoint changed file bytes.");
        await backend.CallAsync(session, "database.execute", "{\"sql\":\"CREATE TABLE data(value INTEGER)\"}");
        var inserted = await backend.CallAsync(session, "database.execute", "{\"sql\":\"INSERT INTO data(value) VALUES(?1)\",\"parameters\":[{\"kind\":\"integer\",\"integer\":\"9223372036854775807\"}]}");
        Check(inserted.GetProperty("ok").GetBoolean() && inserted.GetProperty("value").GetProperty("lastInsertRowId").ValueKind == JsonValueKind.String, "SQLite insert ID was not lossless.");
        var query = await backend.CallAsync(session, "database.query", "{\"sql\":\"SELECT value FROM data\"}");
        Check(query.GetProperty("value").GetProperty("rows")[0].GetProperty("value").GetProperty("integer").GetString() == "9223372036854775807", "SQLite Int64 changed across the guest binding.");
        var invalid = await backend.CallAsync(session, "database.execute", "{\"sql\":\"INSERT INTO data(value) VALUES(?1)\",\"parameters\":[{\"kind\":\"integer\",\"integer\":\"01\"}]}");
        Check(!invalid.GetProperty("ok").GetBoolean(), "A noncanonical SQLite integer was accepted.");
        var output = await backend.StreamAsync(session, "tools.output", "{\"alias\":\"self\",\"arguments\":[\"--child-echo\",\"synthetic\"]}");
        var end = output[^1];
        Check(end.GetProperty("type").GetString() == "stream-end" && end.GetProperty("ok").GetBoolean(),
            end.TryGetProperty("error", out var error) ? $"Process stream failed: {error.GetProperty("code")}." : "Missing process stream end.");
        var events = output[..^1].Select(item => item.GetProperty("value")).ToArray();
        Check(events.Length > 0 && events[^1].GetProperty("kind").GetString() == "exit"
            && events.Count(item => item.GetProperty("kind").GetString() == "exit") == 1, "Expected exactly one final process exit event.");
        var exitCode = events[^1].GetProperty("exitCode").GetInt32();
        Check(exitCode == 7, $"Expected child exit code 7, received {exitCode}.");
        var arguments = await backend.CallAsync(session, "app.arguments", "{}");
        Check(arguments.GetProperty("value").GetProperty("positionals")[0].GetString() == "synthetic", "Explicit CLI argument binding failed.");
        await session.StopAsync();
    });
    return Task.CompletedTask;
}

static async Task Opener()
{
    var launched = new List<string>();
    var opener = new DesktopOpener(["https"], (value, token) => { token.ThrowIfCancellationRequested(); launched.Add(value); return Task.CompletedTask; });
    await opener.OpenUriAsync(new("https://example.invalid/synthetic"));
    Check(launched.Count == 1, "The permitted URI was not submitted to the configured launcher.");
    await ThrowsAsync<UnauthorizedAccessException>(() => opener.OpenUriAsync(new("file:///ungranted")));
    Throws<ArgumentException>(() => new DesktopOpener(["FILE"]));
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    await files.WriteAsync("synthetic.bin", new byte[] { 1 });
    await opener.OpenFileAsync(files, "synthetic.bin");
    await ThrowsAsync<UnauthorizedAccessException>(() => opener.OpenFileAsync(files, "../outside.bin"));
    Check(launched.Count == 2, "A rejected opener request reached the launcher.");
    var revealed = await opener.RevealFileAsync(files, "synthetic.bin");
    Check(revealed.Submitted && !revealed.SelectionRequested && launched.Count == 3 && launched[2] == temporary.Path, "The custom reveal fallback did not open the containing folder.");
}

static async Task NetworkGuestBindings()
{
    await using var server = new LoopbackServer(async (request, stream, token) =>
    {
        if (request.Contains("Upgrade: websocket", StringComparison.OrdinalIgnoreCase))
        {
            await WebSocketHandshake(request, stream, token);
            if (request.StartsWith("GET /message ", StringComparison.Ordinal))
                await stream.WriteAsync(new byte[] { 0x81, 2, (byte)'o', (byte)'k', 0x88, 2, 3, 232 }, token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        else await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok", token);
    });
    var socketOrigin = new UriBuilder(server.Origin) { Scheme = "ws" }.Uri;
    using var temporary = new TempDirectory();
    using var files = new ScopedFileSystem(temporary.Path, FilePermissions.Read | FilePermissions.Write);
    var backend = new GuestBackend();
    var builder = DesktopApplication.CreateBuilder(backend);
    var plugins = new DesktopPluginRegistry();
    plugins.Add(new HttpPlugin("http", new([server.Origin])));
    plugins.Add(new WebSocketPlugin("sockets", [socketOrigin]));
    plugins.Add(new JsonStorePlugin("settings", new(files, "state.json", ExtensionJson.Default.JsonElement, () =>
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    })));
    plugins.Install(builder);
    foreach (var endpoint in new[] { "http.send", "sockets.connect", "sockets.receive", "sockets.send", "settings.load", "settings.save" }) builder.Permissions.AllowLocal(endpoint);
    using var application = builder.Build();
    application.Run(async session =>
    {
        await session.CreateWindowAsync(new());
        var http = await backend.StreamAsync(session, "http.send", "{\"method\":\"GET\",\"destination\":\"" + server.Origin + "\"}");
        Check(http.Any(item => item.TryGetProperty("value", out var value) && value.GetProperty("kind").GetString() == "body" && value.GetProperty("data").GetString() == "b2s="), "HTTP guest stream lost its body.");
        var socket = await backend.CallAsync(session, "sockets.connect", "{\"destination\":\"" + new Uri(socketOrigin, "/message") + "\"}");
        var lease = socket.GetProperty("value").GetProperty("token").GetString();
        var received = await backend.StreamAsync(session, "sockets.receive", "{\"token\":\"" + lease + "\"}");
        Check(received.Any(item => item.TryGetProperty("value", out var value) && value.GetProperty("kind").GetString() == "text" && value.GetProperty("data").GetString() == "b2s="), "Socket guest stream lost its message.");
        var idle = await backend.CallAsync(session, "sockets.connect", "{\"destination\":\"" + new Uri(socketOrigin, "/idle") + "\"}");
        var oldLease = idle.GetProperty("value").GetProperty("token").GetString();
        await backend.CommitNewDocumentAsync(session);
        var stale = await backend.CallAsync(session, "sockets.send", "{\"token\":\"" + oldLease + "\",\"data\":\"AA==\"}");
        Check(!stale.GetProperty("ok").GetBoolean(), "A replacement document reused an old socket lease.");
        var saved = await backend.CallAsync(session, "settings.save", "{\"counter\":42}");
        var loaded = await backend.CallAsync(session, "settings.load", "{}");
        Check(saved.GetProperty("value").GetProperty("counter").GetInt32() == 42 && loaded.GetProperty("value").GetProperty("counter").GetInt32() == 42, "Store guest snapshots were not persisted.");
        await session.StopAsync();
    });
}
static async Task WriteAsync(Stream stream, string text, CancellationToken cancellation) => await stream.WriteAsync(Encoding.ASCII.GetBytes(text), cancellation);
static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}
static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

internal sealed class ManualDeadline
{
    private CancellationTokenSource? pending;
    internal ScopedHttpClient Client(Uri origin) => new([origin], timeout: TimeSpan.FromMinutes(3))
    {
        ScheduleTimeout = (source, timeout) =>
        {
            if (timeout != TimeSpan.FromMinutes(3) || pending is not null)
                throw new InvalidOperationException("Unexpected HTTP operation deadline.");
            pending = source;
        }
    };
    internal void Expire() => (pending ?? throw new InvalidOperationException("Missing deadline.")).Cancel();
}
internal sealed record StoreState(int Counter);
internal sealed class ResponseProbeStream(byte[] bytes) : MemoryStream(bytes, false)
{
    public bool WasDisposed { get; private set; }
    public int ReadCalls { get; private set; }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    { ReadCalls++; return base.ReadAsync(buffer, cancellationToken); }
    protected override void Dispose(bool disposing) { if (disposing) WasDisposed = true; base.Dispose(disposing); }
}
[JsonSerializable(typeof(StoreState))]
internal partial class TestJson : JsonSerializerContext;
internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = NetWiv.Desktop.Testing.TestTemporaryDirectory.Create("netwiv-test-");
    public void Dispose() => Directory.Delete(Path, true);
}
internal sealed class OwnedService(List<string> events) : IDisposable { public void Dispose() => events.Add("disposed"); }
internal sealed class ServiceCycle;
internal sealed class RecordingContext : SynchronizationContext
{
    private int posted;
    public int PostCount => Volatile.Read(ref posted);
    public override void Post(SendOrPostCallback callback, object? state)
    {
        Interlocked.Increment(ref posted);
        // Let a regression release its handles; any captured continuation fails the assertion.
        ThreadPool.QueueUserWorkItem(_ => callback(state));
    }
}
internal sealed class SlowOwnedService : IAsyncDisposable
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async ValueTask DisposeAsync() { Started.SetResult(); await Release.Task; }
}
internal sealed class TestPlugin(string id, List<string> events, Action<DesktopPluginRegistration>? register = null, bool failStart = false) : IDesktopPlugin
{
    public string Id => id;
    public void Register(DesktopPluginRegistration registration) => register?.Invoke(registration);
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation)
    {
        events.Add("start " + Id);
        if (failStart) throw new InvalidOperationException("synthetic startup failure");
        return ValueTask.CompletedTask;
    }
    public ValueTask StopAsync(CancellationToken cancellation) { events.Add("stop " + Id); return ValueTask.CompletedTask; }
}
internal sealed class NeverBackend : IDesktopBackend
{
    public void Run(DesktopBackendContext context) => throw new NotSupportedException();
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken cancellation = default) => throw new NotSupportedException();
    public void RequestStop() { }
}
internal sealed class LifecycleBackend : IDesktopBackend
{
    private readonly AutoResetEvent wake = new(false);
    private volatile bool stopping;
    public void Run(DesktopBackendContext context)
    {
        var dispatcher = new QueuedUiDispatcher(() => wake.Set());
        context.Start(dispatcher, new("https://netwiv.localhost/"));
        while (!stopping)
        {
            if (!wake.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("No lifecycle UI wake.");
            dispatcher.Drain();
        }
        context.Stopping();
    }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken cancellation = default) => throw new NotSupportedException();
    public void RequestStop() { stopping = true; wake.Set(); }
}
internal sealed class LoopbackServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task accepting;
    private readonly List<Task> requests = [];
    private readonly Func<string, Stream, CancellationToken, Task> handler;
    public LoopbackServer(Func<string, Stream, CancellationToken, Task> handler)
    {
        this.handler = handler;
        listener.Start();
        Origin = new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        accepting = AcceptAsync();
    }
    public Uri Origin { get; }
    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                requests.Add(ServeAsync(client));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var request = new StringBuilder();
                var one = new byte[1];
                while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (request.Length > 8192 || await stream.ReadAsync(one, stop.Token) == 0) throw new IOException("Invalid synthetic request.");
                    request.Append((char)one[0]);
                }
                await handler(request.ToString(), stream, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (IOException) when (stop.IsCancellationRequested) { }
        }
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        await accepting;
        listener.Stop();
        await Task.WhenAll(requests);
        stop.Dispose();
    }
}

internal sealed class GuestBackend : IDesktopBackend, IWindowHost, IWebViewHost
{
    private readonly AutoResetEvent wake = new(false);
    private readonly Dictionary<string, TaskCompletionSource<JsonElement[]>> requests = [];
    private readonly Dictionary<string, List<JsonElement>> messages = [];
    private WebViewCallbacks callbacks = null!;
    private DocumentActivation activation = null!;
    private volatile bool stopping;
    private static readonly Uri Local = new("https://netwiv.localhost/");
    public int InitialCredits { get; init; } = 4;
    public bool AutoCredit { get; set; } = true;
    public Action<JsonElement>? StreamItemReceived { get; set; }
    public IWebViewHost WebView => this;
    public void Run(DesktopBackendContext context)
    {
        var dispatcher = new QueuedUiDispatcher(() => wake.Set());
        context.Start(dispatcher, Local);
        while (!stopping)
        {
            if (!wake.WaitOne(TimeSpan.FromSeconds(30))) throw new TimeoutException("No UI wake or stop request.");
            dispatcher.Drain();
        }
        context.Stopping();
    }
    public void RequestStop() { stopping = true; wake.Set(); }
    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken cancellation = default)
    {
        this.callbacks = callbacks;
        activation = callbacks.CommitDocument(Local, "synthetic-nonce");
        return ValueTask.FromResult<IWindowHost>(this);
    }
    public async Task<JsonElement> CallAsync(DesktopSession session, string endpoint, string arguments) =>
        (await SendAsync(session, endpoint, arguments, "invoke"))[0];
    public Task<JsonElement[]> StreamAsync(DesktopSession session, string endpoint, string arguments) => SendAsync(session, endpoint, arguments, "stream");
    public async Task CommitNewDocumentAsync(DesktopSession session) => await session.Dispatcher.InvokeAsync(() =>
    {
        activation = callbacks.CommitDocument(Local, "synthetic-replacement");
        foreach (var completion in requests.Values) completion.TrySetCanceled();
        requests.Clear();
        messages.Clear();
        return true;
    });
    public async Task CreditAsync(DesktopSession session, JsonElement item, bool resumeAutomatic = false) =>
        await session.Dispatcher.InvokeAsync(() =>
        {
            // Switch modes only after the previous delivery has returned. Never acknowledge it twice.
            AutoCredit = resumeAutomatic;
            Control("credit", item);
            return true;
        });
    public async Task CancelAsync(DesktopSession session, JsonElement item) => await session.Dispatcher.InvokeAsync(() =>
    { Control("cancel", item); return true; });
    private void Control(string type, JsonElement item) => callbacks.MessageReceived(new("{\"version\":1,\"type\":\"" + type + "\",\"id\":\"" + item.GetProperty("id").GetString()
        + "\",\"sequence\":\"" + item.GetProperty("sequence").GetString() + "\",\"epoch\":\"" + activation.Epoch
        + "\",\"capability\":\"" + activation.Capability + "\"}", Local, NativeFrameKind.MainFrame));
    private async Task<JsonElement[]> SendAsync(DesktopSession session, string endpoint, string arguments, string type)
    {
        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<JsonElement[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.Dispatcher.InvokeAsync(() =>
        {
            requests.Add(id, completion);
            messages.Add(id, []);
            callbacks.MessageReceived(new("{\"version\":1,\"type\":\"" + type + "\",\"id\":\"" + id + "\",\"endpoint\":\"" + endpoint
                + "\",\"args\":" + arguments + ",\"credits\":" + InitialCredits + ",\"epoch\":\"" + activation.Epoch + "\",\"capability\":\"" + activation.Capability + "\"}", Local, NativeFrameKind.MainFrame));
            return true;
        });
        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
    public ValueTask EvaluateAsync(string script)
    {
        const string marker = "?.receive(";
        var start = script.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return ValueTask.CompletedTask;
        var payload = script[(start + marker.Length)..^3];
        if (!payload.StartsWith("{\"", StringComparison.Ordinal)) return ValueTask.CompletedTask;
        using var json = JsonDocument.Parse(payload);
        var value = json.RootElement.Clone();
        var id = value.GetProperty("id").GetString()!;
        if (!messages.TryGetValue(id, out var received)) return ValueTask.CompletedTask;
        received.Add(value);
        var type = value.GetProperty("type").GetString();
        if (type is "result" or "stream-end")
        {
            requests.Remove(id, out var completion);
            messages.Remove(id);
            completion!.SetResult(received.ToArray());
        }
        else if (type == "stream-item")
        {
            StreamItemReceived?.Invoke(value);
            if (AutoCredit) Control("credit", value);
        }
        return ValueTask.CompletedTask;
    }
    public ValueTask EvaluateDocumentAsync(string nonce, string script) => EvaluateAsync(script);
    public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
    public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
    public ValueTask ShowAsync() => ValueTask.CompletedTask;
    public ValueTask FocusAsync() => ValueTask.CompletedTask;
    public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
    public ValueTask CloseAsync() { callbacks.Closed(); return ValueTask.CompletedTask; }
}
