using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;

await ProtectedAssetTests.Run();
foreach (var invalid in new[] { "css:invalid;location.reload()", "css:", "reload:", "other:valid", "css:../file", "css:a:b" })
    Equal("", AssetBundle.ParseDevelopmentSignal(invalid));
Equal("reload:valid_1-a", AssetBundle.ParseDevelopmentSignal(" reload:valid_1-a "));
byte[] mutable = Encoding.UTF8.GetBytes("hello");
AssetBundle bundle = AssetBundle.FromFiles([new("index.html", mutable), new("nested/한글.js", "export{}"u8.ToArray())]);
mutable[0] = 0;
ResourceResponse root = await Request("https://netwiv.localhost/");
Equal(200, root.Status);
Equal("hello", Encoding.UTF8.GetString(root.Body.Span));
Equal("text/html; charset=utf-8", root.ContentType);
Equal(200, (await Request("netwiv://app/nested/%ED%95%9C%EA%B8%80.js")).Status);
Equal(root.Body.Length, (await Request("netwiv://app/index.html", "HEAD")).Body.Length);
foreach (var (range, expected, header) in new[] { ("bytes=1-3", "ell", "bytes 1-3/5"), ("bytes=2-", "llo", "bytes 2-4/5"), ("bytes=-2", "lo", "bytes 3-4/5"), ("bytes=-99", "hello", "bytes 0-4/5"), ("bytes=0-999", "hello", "bytes 0-4/5") })
{
    var response = await Ranged(range);
    Equal(206, response.Status);
    Equal(expected, Encoding.UTF8.GetString(response.Body.Span));
    Equal(header, response.Headers!.Single(pair => pair.Key == "Content-Range").Value);
}
foreach (string range in new[] { "bytes=5-", "bytes=-0", "bytes=3-2", "bytes=99999999999999999999999999999999-", "bytes=+0-1", "bytes=0--1", "bytes=abc", "bytes=-" })
{
    var response = await Ranged(range);
    Equal(416, response.Status);
    Equal(0, response.Body.Length);
    Equal("bytes */5", response.Headers!.Single(pair => pair.Key == "Content-Range").Value);
}
Equal(200, (await Ranged("bytes=0-0,2-2")).Status);
Equal(200, (await Ranged("items=0-0")).Status);
Equal(200, (await bundle.HandleAsync(new(new("netwiv://app/"), "HEAD", [new("Range", "bytes=1-2")], default))).Status);
Equal(200, (await bundle.HandleAsync(new(new("netwiv://app/"), "GET", [new("Range", "bytes=1-2"), new("If-Range", "\"unknown\"")], default))).Status);
Equal(200, (await bundle.HandleAsync(new(new("netwiv://app/"), "GET", [new("Range", "bytes=1-2"), new("range", "bytes=2-3")], default))).Status);
var empty = AssetBundle.FromFiles([new("empty", ReadOnlyMemory<byte>.Empty)]);
Equal(416, (await empty.HandleAsync(new(new("netwiv://app/empty"), "GET", [new("Range", "bytes=0-")], default))).Status);
Equal(405, (await Request("netwiv://app/index.html", "POST")).Status);
Equal(404, (await Request("netwiv://app/missing")).Status);
Equal((await Request("netwiv://app/missing")).Body.Length, (await Request("netwiv://app/missing", "HEAD")).Body.Length);
foreach (string uri in new[] { "https://example.invalid/index.html", "https://netwiv.localhost:444/index.html", "https://user@netwiv.localhost/index.html", "http://netwiv.localhost/index.html", "netwiv://app:123/index.html" })
    Equal(403, (await Request(uri)).Status);
foreach (string uri in new[] { "netwiv://app/nested%2fsecret", "netwiv://app/nested%5csecret", "netwiv://app/%252e%252e/secret", "netwiv://app/%00" })
    Equal(400, (await Request(uri)).Status);
foreach (string path in new[] { "../index.html", "a/../b", "/index.html", "a//b", "a/", "a/.", "a/..", "  ", "a\nb", "C:/secret", "a\\b", "a%2fb" })
    Throws<ArgumentException>(() => AssetBundle.FromFiles([new(path, "x"u8.ToArray())]));
Throws<InvalidDataException>(() => AssetBundle.FromFiles([new("a", new byte[3])], new() { MaximumFileBytes = 2 }));
Throws<InvalidDataException>(() => AssetBundle.FromFiles([new("a", new byte[2]), new("b", new byte[2])], new() { MaximumTotalBytes = 3 }));
Throws<InvalidDataException>(() => AssetBundle.FromFiles([new("a", new byte[1]), new("a", new byte[1])]));
Throws<ArgumentException>(() => AssetBundle.FromFiles([new("a", new byte[1], "text/plain\r\nInjected: yes")]));
Throws<ArgumentException>(() => AssetBundle.FromFiles([], new() { ContentSecurityPolicy = "default-src 'none'\nInjected" }));
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    Throws<OperationCanceledException>(() => bundle.HandleAsync(new(new("netwiv://app/"), "GET", [], default), cancelled.Token));
}
string directory = NetWiv.Desktop.Testing.TestTemporaryDirectory.Create("netwiv-assets-");
try
{
    File.WriteAllText(Path.Combine(directory, "index.html"), "snapshot");
    AssetBundle snapshot = AssetBundle.FromDirectory(directory);
    File.WriteAllText(Path.Combine(directory, "index.html"), "changed");
    ResourceResponse response = await snapshot.HandleAsync(new(new("netwiv://app/"), "GET", [], default));
    Equal("snapshot", Encoding.UTF8.GetString(response.Body.Span));
    var web = Directory.CreateDirectory(Path.Combine(directory, "wwwroot")).FullName;
    File.WriteAllText(Path.Combine(web, "_desktop-bridge.js"), "original module");
    var sdkRequest = new ResourceRequest(new("netwiv://app/netwiv-desktop.js"), "GET", [], default);
    Equal(404, (await AssetBundle.FromDirectory(web).HandleAsync(sdkRequest)).Status);
    File.WriteAllText(Path.Combine(directory, "app.deployment.json"), """{"schemaVersion":1,"runtimeIdentifier":"win-x64","backend":"windows"}""");
    var sdkResponse = await AssetBundle.FromDirectory(web).HandleAsync(sdkRequest);
    Equal(200, sdkResponse.Status);
    Equal("original module", Encoding.UTF8.GetString(sdkResponse.Body.Span));
    Throws<InvalidDataException>(() => AssetBundle.FromDirectory(web, new() { MaximumFileBytes = 4 }));
    File.WriteAllText(Path.Combine(web, "second"), "another");
    Throws<InvalidDataException>(() => AssetBundle.FromDirectory(web, new() { MaximumFileCount = 1 }));
    Throws<InvalidDataException>(() => AssetBundle.FromDirectory(web, new() { MaximumTotalBytes = 16 }));
    File.WriteAllText(Path.Combine(web, "netwiv-desktop.js"), "ambiguous");
    Throws<InvalidDataException>(() => AssetBundle.FromDirectory(web));
    using var document = new CancellationTokenSource();
    using var files = new FileAssetRegistry(new("netwiv://app/"), maximumOpenFiles: 1, maximumRangeBytes: 3, maximumWholeFileBytes: 4);
    using var otherView = new FileAssetRegistry(new("netwiv://app/"));
    using var capability = files.Grant(Path.Combine(directory, "index.html"), document.Token);
    Equal(false, capability.Uri.AbsoluteUri.Contains(directory, StringComparison.Ordinal));
    Equal(413, (await FileRequest()).Status);
    var fileHead = await FileRequest("HEAD");
    Equal(200, fileHead.Status);
    Equal(0, fileHead.Body.Length);
    Equal(7L, fileHead.HeadRepresentationLength);
    var chunk = await FileRequest("GET", "bytes=1-");
    Equal(206, chunk.Status);
    Equal("han", Encoding.UTF8.GetString(chunk.Body.Span));
    Equal("bytes 1-3/7", chunk.Headers!.Single(pair => pair.Key == "Content-Range").Value);
    Equal("sandbox; default-src 'none'", chunk.Headers!.Single(pair => pair.Key == "Content-Security-Policy").Value);
    Equal(416, (await FileRequest("GET", "bytes=7-")).Status);
    Equal(404, (await otherView.HandleAsync(new(capability.Uri, "GET", [], default))).Status);
    Equal(403, (await files.HandleAsync(new(new("https://example.invalid" + capability.Uri.AbsolutePath), "GET", [], default))).Status);
    Throws<InvalidOperationException>(() => files.Grant(Path.Combine(directory, "index.html"), document.Token));
    Throws<ArgumentException>(() => files.Grant(Path.Combine(directory, "index.html"), default));
    // The capability owns the open file, not a pathname that can be swapped after approval.
    File.Move(Path.Combine(directory, "index.html"), Path.Combine(directory, "moved.html"));
    File.WriteAllText(Path.Combine(directory, "index.html"), "different");
    Equal("cha", Encoding.UTF8.GetString((await FileRequest("GET", "bytes=0-2")).Body.Span));
    var direct = await files.HandleStreamAsync(new(capability.Uri, "GET", [new("Range", "bytes=0-6")], default));
    Equal(206, direct.Status);
    Equal(0, direct.Body.Length);
    Equal(3L, direct.BodyLength);
    await using var streamed = direct.BodyStream!;
    Equal((int)'c', streamed.ReadByte());
    var held = new List<Stream>();
    for (int i = 0; i < 63; i++)
        held.Add((await files.HandleStreamAsync(new(capability.Uri, "GET", [new("Range", "bytes=1-2")], default))).BodyStream!);
    Equal(429, (await FileRequest()).Status);
    foreach (var stream in held) await stream.DisposeAsync();
    Equal(413, (await files.HandleStreamAsync(new(capability.Uri, "GET", [], default))).Status);
    Equal(200, (await FileRequest("HEAD")).Status);
    document.Cancel();
    Throws<ObjectDisposedException>(() => streamed.ReadByte());
    Equal(404, (await FileRequest()).Status);
    using var nextDocument = new CancellationTokenSource();
    using var next = files.Grant(Path.Combine(directory, "index.html"), nextDocument.Token);
    Equal(false, capability.Uri == next.Uri);
    files.Dispose();
    Equal(404, (await files.HandleAsync(new(next.Uri, "GET", [], default))).Status);
    Throws<ObjectDisposedException>(() => files.Grant(Path.Combine(directory, "index.html"), nextDocument.Token));
    ValueTask<ResourceResponse> FileRequest(string method = "GET", string? range = null) =>
        files.HandleAsync(new(capability.Uri, method, range is null ? [] : [new("Range", range)], default));
    Directory.CreateDirectory(Path.Combine(directory, "one", "two"));
    Throws<InvalidDataException>(() => AssetBundle.FromDirectory(directory, new() { MaximumFileCount = 1 }));
}
finally { Directory.Delete(directory, recursive: true); }
Console.WriteLine("PASS immutable assets, origin/path boundaries, byte ranges, document-owned file capabilities, budgets, cancellation and snapshot");

ValueTask<ResourceResponse> Request(string uri, string method = "GET") => bundle.HandleAsync(new(new(uri), method, [], default));
ValueTask<ResourceResponse> Ranged(string range) => bundle.HandleAsync(new(new("netwiv://app/"), "GET", [new("Range", range)], default));
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, received {actual}.");
}
static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
