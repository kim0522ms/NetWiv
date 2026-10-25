using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunEngineOptionsScenario()
    {
        const string argumentsAgent = "NetWiv Args Agent/1.0 (quoted \"token\"; tail\\)", initialAgent = "NetWiv Initial Agent/1.0";
        const string runtimeAgent = "NetWiv Runtime Agent/1.0", childAgent = "NetWiv Child Args/1.0";
        using var proxy = new EngineOptionsProxy();
        var reports = Channel.CreateUnbounded<EngineOptionsReport>();
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        builder.Endpoints.Add("engine-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
        {
            string[] fields = value.Split('|');
            if (fields.Length != 4 || fields[0] != proxy.Nonce || context.WindowId != "engine-options"
                || context.Origin.Scheme != "http" || context.Origin.Host != proxy.Origin.Host
                || context.WebViewId is not ("engine-options:main" or "engine-options-child"))
                throw new InvalidOperationException("Engine option observation lost its owned native source.");
            reports.Writer.TryWrite(new(context.WebViewId, fields[1], fields[2], fields[3]));
            return ValueTask.FromResult(value);
        });
        builder.Permissions.AllowOrigin("engine-report", proxy.Origin);
        using DesktopApplication app = builder.Build();
        Task startup = Task.CompletedTask;
        try { app.Run(session => new ValueTask(startup = Exercise(session))); }
        finally { startup.GetAwaiter().GetResult(); }

        async Task Exercise(DesktopSession session)
        {
            try
            {
                // WebView2 can normalize regional display languages (fr-FR becomes fr).
                // Request supported neutral locales so both DOM and HTTP comparisons are exact.
                DesktopWindow main = await session.CreateWindowAsync(new() { Id = "engine-options", Visible = false }, Options("main", "fr", argumentsAgent, initialAgent));
                await Verify("main-initial", main.WebView, initialAgent, "fr");
                await main.WebView.SetUserAgentAsync(runtimeAgent);
                await Probe(main.WebView, "main-runtime");
                await Verify("main-runtime", main.WebView, runtimeAgent, "fr");
                await main.WebView.SetUserAgentAsync(null);
                await Probe(main.WebView, "main-arguments");
                await Verify("main-arguments", main.WebView, argumentsAgent, "fr");

                DesktopWebView child = await main.CreateWebViewAsync("engine-options-child", Options("child", "ja", childAgent), new(10, 10, 320, 180));
                await Verify("child-initial", child, childAgent, "ja");
                await child.SetUserAgentAsync("NetWiv Child Runtime/1.0");
                await Probe(child, "child-runtime");
                await Verify("child-runtime", child, "NetWiv Child Runtime/1.0", "ja");
                await Probe(main.WebView, "main-isolated");
                await Verify("main-isolated", main.WebView, argumentsAgent, "fr");
                await child.SetUserAgentAsync(null);
                await Probe(child, "child-reset");
                await Verify("child-reset", child, childAgent, "ja");
                await child.CloseAsync();
                try { await child.SetUserAgentAsync(runtimeAgent); throw new InvalidOperationException("A closed view admitted a user-agent change."); }
                catch (ObjectDisposedException) { }
                await main.CloseAsync();
                if (await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0)
                    throw new InvalidOperationException("Engine option owners survived native closure.");
            }
            finally { await session.StopAsync(); }
        }

        WebViewOptions Options(string name, string language, string browserAgent, string? userAgent = null) => new()
        {
            Source = new Uri(proxy.Origin, proxy.Prefix + name + ".html"), UserAgent = userAgent,
            Context = new BrowserContextOptions
            {
                Ephemeral = true, Language = language, Proxy = proxy.Address,
                AdditionalBrowserArguments = ["--user-agent=" + browserAgent]
            }
        };

        async Task Verify(string tag, DesktopWebView view, string agent, string language)
        {
            EngineOptionsReport report = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            if (report.View != view.Id || report.Tag != tag || report.Agent != agent || !report.Language.Equals(language, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Native document options did not match at " + tag
                    + $" (view={report.View == view.Id}, tag={report.Tag == tag}, agent={report.Agent == agent}, language={report.Language.Equals(language, StringComparison.OrdinalIgnoreCase)}).");
            if (!proxy.Requests.TryGetValue(tag, out EngineProxyRequest? request) || request.Agent != agent
                || !request.Language.Split(',')[0].Equals(language, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The actual proxy request did not carry the selected user-agent/language at " + tag + ".");
        }
    }

    private static ValueTask Probe(DesktopWebView view, string tag) => view.EvaluateAsync("void window.engineProbe('" + tag + "');");
    private sealed record EngineOptionsReport(string View, string Tag, string Agent, string Language);
    private sealed record EngineProxyRequest(string Agent, string Language);

    // A loopback fixture endpoint, not a forwarding proxy: only its nonce-scoped
    // reserved .test origin is served. Other requests are rejected without capture.
    private sealed class EngineOptionsProxy : IDisposable, IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource lifetime = new();
        private readonly List<Task> connections = [];
        private readonly Task accepting;
        internal readonly ConcurrentDictionary<string, EngineProxyRequest> Requests = new();
        internal string Nonce { get; } = Guid.NewGuid().ToString("N");
        internal Uri Origin { get; } = new("http://netwiv-engine-options.test/");
        internal string Prefix => "/" + Nonce + "/";
        internal Uri Address { get; }

        internal EngineOptionsProxy()
        {
            listener.Start();
            Address = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port);
            accepting = AcceptAsync();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    for (int index = connections.Count - 1; index >= 0; index--)
                    {
                        if (!connections[index].IsCompleted) continue;
                        connections[index].GetAwaiter().GetResult();
                        connections.RemoveAt(index);
                    }
                    TcpClient client = await listener.AcceptTcpClientAsync(lifetime.Token);
                    if (connections.Count >= 16) { client.Dispose(); continue; }
                    connections.Add(ServeAsync(client));
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (SocketException) when (lifetime.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (lifetime.IsCancellationRequested) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    NetworkStream stream = client.GetStream();
                    byte[] headers = new byte[16 * 1024];
                    int used = 0, end;
                    do
                    {
                        int read = await stream.ReadAsync(headers.AsMemory(used), timeout.Token);
                        if (read == 0) return;
                        used += read;
                        end = headers.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
                    } while (end < 0 && used < headers.Length);
                    if (end < 0) return;
                    string[] lines = Encoding.ASCII.GetString(headers, 0, end).Split("\r\n");
                    string[] first = lines[0].Split(' ', 3);
                    if (first.Length != 3 || first[0] != "GET" || !Uri.TryCreate(first[1], UriKind.Absolute, out Uri? uri)
                        || uri.Scheme != "http" || uri.Host != Origin.Host || !uri.IsDefaultPort || !uri.AbsolutePath.StartsWith(Prefix, StringComparison.Ordinal))
                    { await Respond(stream, 403, "text/plain", ReadOnlyMemory<byte>.Empty, timeout.Token); return; }
                    string path = uri.AbsolutePath[Prefix.Length..];
                    if (path.StartsWith("probe/", StringComparison.Ordinal))
                    {
                        string Header(string name) => lines.Skip(1).FirstOrDefault(line => line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim() ?? "";
                        Requests[path[6..]] = new(Header("User-Agent"), Header("Accept-Language"));
                        await Respond(stream, 200, "text/plain", Encoding.ASCII.GetBytes(Nonce), timeout.Token);
                    }
                    else if (FrontendAssets.TryGetValue("/" + path, out byte[]? module))
                        await Respond(stream, 200, "text/javascript", module, timeout.Token);
                    else if (path is "main.html" or "child.html")
                    {
                        string name = path[..^5];
                        string html = "<!doctype html><title>Owned engine options</title><script type=module>import {connectDesktopClient,defineEndpoint} from '"
                            + Prefix + "netwiv-desktop.js';window.engineProbe=async tag=>{const response=await fetch('" + Prefix
                            + "probe/'+tag,{cache:'no-store'});if(await response.text()!=='" + Nonce + "')throw Error('owned proxy response');"
                            + "const c=await connectDesktopClient();try{await c.invoke(defineEndpoint('engine-report'),'" + Nonce
                            + "|'+tag+'|'+navigator.userAgent+'|'+navigator.language);}finally{c.dispose();}};await window.engineProbe('" + name + "-initial');</script>";
                        await Respond(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html), timeout.Token);
                    }
                    else await Respond(stream, 404, "text/plain", ReadOnlyMemory<byte>.Empty, timeout.Token);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
                catch (IOException) { } // A browser may close an idle or canceled connection.
                catch (SocketException) { }
            }
        }

        private static async Task Respond(NetworkStream stream, int status, string type, ReadOnlyMemory<byte> body, CancellationToken token)
        {
            byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " Fixture\r\nContent-Type: " + type
                + "\r\nContent-Length: " + body.Length + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, token);
            await stream.WriteAsync(body, token);
        }

        public async ValueTask DisposeAsync()
        {
            lifetime.Cancel(); listener.Stop();
            try { await accepting; }
            finally
            {
                try { await Task.WhenAll(connections); }
                finally { lifetime.Dispose(); }
            }
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
