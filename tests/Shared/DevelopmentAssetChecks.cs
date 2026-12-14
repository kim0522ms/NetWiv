using System.Net;
using System.Net.Sockets;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.Testing;

internal static class DevelopmentAssetChecks
{
    private sealed class AssetRejection(TextWriter output) : TextWriter
    {
        public override Encoding Encoding => output.Encoding;
        internal TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value)
        {
            output.WriteLine(value);
            if (value?.StartsWith("Cannot apply development assets:", StringComparison.Ordinal) == true) Observed.TrySetResult();
        }
    }

    internal static int Run(IDesktopBackend backend)
    {
        if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
            throw new PlatformNotSupportedException("Development assets require a managed application.");
        var output = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var file = typeof(DevelopmentAssetChecks).Assembly.GetName().Name + ".styles.css";
        var style = Path.Combine(output, file);
        if (Directory.Exists(output)) throw new InvalidOperationException("Use a dedicated smoke output directory.");
        var fixture = new DirectoryInfo(TestTemporaryDirectory.Create("desktop-live-"));
        var root = fixture.CreateSubdirectory("source").FullName;
        var signal = Path.Combine(fixture.FullName, "signal");
        Directory.CreateDirectory(output);
        try
        {
            Environment.SetEnvironmentVariable("NETWIV_DESKTOP_WATCH", "1");
            Environment.SetEnvironmentVariable("NETWIV_DEV_ASSETS", root);
            Environment.SetEnvironmentVariable("NETWIV_DEV_ASSET_SIGNAL", signal);
            var html = $"""
                <!doctype html><title>first</title>
                <link rel="stylesheet" href="site.css?v=1">
                <link rel="stylesheet" href="{file}">
                <script src="main.js"></script><input id="text" value="fresh">
                """;
            void Write(string path, string text) => File.WriteAllText(Path.Combine(root, path), text);
            Write("index.html", html);
            Write("site.css", "body{color:rgb(1,2,3)}");
            Write("main.js", "window.edition=1");
            File.WriteAllText(style, "body{background-color:rgb(4,5,6)}");
            File.WriteAllText(signal, "");
            AppContext.SetSwitch("NetWiv.DevelopmentAssets", false);
            if (AssetBundle.FromDirectory(output).Count != 1) throw new InvalidOperationException("Environment alone enabled live assets.");
            AppContext.SetSwitch("NetWiv.DevelopmentAssets", true);
            foreach (var name in new[] { "netwiv.deployment.json", "app.deployment.json" })
            {
                var marker = Path.Combine(AppContext.BaseDirectory, name);
                using (new FileStream(marker, FileMode.CreateNew)) { }
                try
                {
                    if (AssetBundle.FromDirectory(output).Count != 1) throw new InvalidOperationException("A deployment allowed live assets.");
                }
                finally { File.Delete(marker); }
            }
            var bundle = AssetBundle.FromDirectory(output, new() { MaximumFileBytes = 4096 });
            var options = new WebViewOptions { ResourceHandler = bundle.HandleAsync };
            using var app = DesktopApplication.CreateBuilder(backend).Build();
            app.Run(async session =>
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                try
                {
                    var window = await session.CreateWindowAsync(new(), options);
                    var main = window.WebView;
                    var child = await window.CreateWebViewAsync("nested", options, new LogicalRect(0, 0, 240, 120));
                    await using var server = new SyntheticPageServer();
                    var external = (await session.CreateWindowAsync(new() { Id = "external" }, options with { Source = server.Url })).WebView;
                    await ScriptEvaluationSmoke.Ready(external, "Synthetic", timeout.Token);
                    var externalLifetime = external.DocumentLifetime;
                    foreach (var view in new[] { main, child })
                    {
                        await Expect(view, "window.edition===1&&document.readyState==='complete'&&getComputedStyle(document.body).color==='rgb(1, 2, 3)'");
                        await view.EvaluateScriptAsync("(window.original=document.querySelector('link'),document.getElementById('text').value='keep')", timeout.Token);
                    }
                    var previous = main.DocumentLifetime;
                    var script = new ResourceRequest(new Uri(session.LocalAssetBase, "main.js"), "GET", [], default);
                    var original = (await bundle.HandleAsync(script)).Body;
                    Write("site.css", "body{color:rgb(8,9,10)}");
                    Write("oversize", new string('x', 4097));
                    var errors = Console.Error;
                    var rejection = new AssetRejection(errors);
                    Console.SetError(rejection);
                    try
                    {
                        File.WriteAllText(signal, "css:oversize");
                        await rejection.Observed.Task.WaitAsync(timeout.Token);
                    }
                    finally { Console.SetError(errors); }
                    var unchanged = await bundle.HandleAsync(new(new Uri(session.LocalAssetBase, "site.css"), "GET", [], default));
                    if (File.Exists(signal + ".applied") || !unchanged.Body.Span.SequenceEqual("body{color:rgb(1,2,3)}"u8))
                        throw new InvalidOperationException("An invalid asset update replaced the previous snapshot.");
                    File.WriteAllText(signal, "");
                    File.Delete(Path.Combine(root, "oversize"));
                    File.WriteAllText(style, "body{background-color:rgb(11,12,13)}");
                    await Signal("reload:first", "css:first");
                    await Signal("reload:same", "noop:same");
                    foreach (var view in new[] { main, child })
                        await Expect(view, "getComputedStyle(document.body).color==='rgb(8, 9, 10)'&&getComputedStyle(document.body).backgroundColor==='rgb(11, 12, 13)'&&document.getElementById('text').value==='keep'&&document.querySelectorAll('link').length===2&&document.querySelector('link')===window.original");
                    if (previous.IsCancellationRequested) throw new InvalidOperationException("CSS replaced the document.");
                    Console.WriteLine("PASS live CSS and isolated styles preserve main and child documents");
                    if (!original.Equals((await bundle.HandleAsync(script)).Body))
                        throw new InvalidOperationException("A CSS edit replaced an unchanged script's storage.");
                    var stamp = File.GetLastWriteTimeUtc(Path.Combine(root, "main.js"));
                    Write("main.js", "window.edition=2");
                    File.SetLastWriteTimeUtc(Path.Combine(root, "main.js"), stamp);
                    await Signal("css:coalesced", "reload:coalesced");
                    if (!original.Span.SequenceEqual("window.edition=1"u8))
                        throw new InvalidOperationException("Updating the script mutated an earlier response.");
                    foreach (var view in new[] { main, child })
                        await Expect(view, "window.edition===2&&document.getElementById('text')?.value==='fresh'");
                    if (!previous.IsCancellationRequested) throw new InvalidOperationException("Changed JavaScript did not reload.");
                    Write("index.html", html.Replace("first", "second"));
                    await Signal("reload:markup", "reload:markup");
                    foreach (var view in new[] { main, child }) await ScriptEvaluationSmoke.Ready(view, "second", timeout.Token);
                    if (externalLifetime.IsCancellationRequested) throw new InvalidOperationException("An external page reloaded.");
                    Console.WriteLine("PASS live JS and HTML reload only local documents");

                    async Task Signal(string value, string expected)
                    {
                        File.WriteAllText(signal + ".next", value);
                        File.Move(signal + ".next", signal, true);
                        while (!File.Exists(signal + ".applied") || File.ReadAllText(signal + ".applied") != expected)
                            await Task.Delay(25, timeout.Token);
                    }
                    async Task Expect(DesktopWebView view, string condition)
                    {
                        while (true)
                        {
                            try
                            {
                                if ((await view.EvaluateScriptAsync(condition, timeout.Token)).GetBoolean()) return;
                            }
                            catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
                            catch (InvalidOperationException) when (!view.IsClosed) { }
                            await Task.Delay(25, timeout.Token);
                        }
                    }
                }
                finally { await session.StopAsync(); }
            });
            return 0;
        }
        finally
        {
            File.Delete(style);
            Directory.Delete(output);
            fixture.Delete(recursive: true);
        }
    }
}

internal sealed class SyntheticPageServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task work;
    internal TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Uri Url { get; }
    internal SyntheticPageServer() { listener.Start(); Url = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/synthetic"); work = RunAsync(); }
    private async Task RunAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                using var peer = await listener.AcceptTcpClientAsync(stop.Token);
                // Chromium may open a spare connection or cancel its favicon request.
                // A closed peer must not terminate the listener for the page navigation.
                try
                {
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    request.CancelAfter(TimeSpan.FromSeconds(2));
                    var stream = peer.GetStream();
                    var buffer = new byte[8192];
                    var length = 0;
                    while (length < buffer.Length)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(length), request.Token);
                        if (read == 0) break;
                        length += read;
                        if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0) continue;
                        if (buffer.AsSpan(0, length).StartsWith("GET /hold "u8))
                        {
                            Held.TrySetResult();
                            await Release.Task.WaitAsync(stop.Token);
                        }
                        const string body = "<!doctype html><meta charset=utf-8><title>Synthetic</title><body>fixture";
                        var reply = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), request.Token);
                        break;
                    }
                }
                catch (IOException error) when (error.InnerException is SocketException) { }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) { }
    }
    public async ValueTask DisposeAsync() { stop.Cancel(); listener.Stop(); try { await work; } catch (SocketException) when (stop.IsCancellationRequested) { } stop.Dispose(); }
}
