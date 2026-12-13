using System.Net;
using System.Net.Sockets;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static class MacProxyChecks
{
    internal static int Run()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(14))
        {
            Console.Error.WriteLine("UNAVAILABLE: WKWebsiteDataStore proxy configuration requires macOS 14 or later.");
            return 2;
        }
        var builder = DesktopApplication.CreateBuilder(new MacOSDesktopBackend());
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Task? work = null;
        app.Run(session => new ValueTask(work = CheckAsync(session)));
        (work ?? throw new InvalidOperationException("Proxy fixture did not start.")).GetAwaiter().GetResult();
        return 0;
    }

    private static async Task CheckAsync(DesktopSession session)
    {
        try
        {
            foreach (var scheme in new[] { "http", "socks5", "https" })
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var token = timeout.Token;
                string nonce = Guid.NewGuid().ToString("N");
                var target = new Uri($"http://{nonce}.test:8080/page");
                var window = await session.CreateWindowAsync(new WindowOptions { Visible = false }, new WebViewOptions
                {
                    Source = target,
                    Context = new() { Ephemeral = true, Proxy = new Uri($"{scheme}://{listener.LocalEndpoint}/") }
                }, token);
                await ServeAsync(listener, scheme, target, nonce, token);
                if (scheme == "https") Console.WriteLine("PASS WKWebView TLS ClientHello to HTTPS proxy");
                else
                {
                    await ScriptEvaluationSmoke.Ready(window.WebView, nonce, token);
                    Console.WriteLine($"PASS WKWebView document loaded through {scheme} proxy");
                }
                await window.CloseAsync();
            }
        }
        finally { await session.StopAsync(); }
    }

    private static async Task ServeAsync(TcpListener listener, string scheme, Uri target, string nonce, CancellationToken token)
    {
        // WebKit can abandon a speculative connection before opening the one used for navigation.
        for (int index = 0; ; index++)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                var stream = client.GetStream();
                if (scheme == "https")
                {
                    // A loopback fixture has no trusted proxy certificate. Stop at the TLS handshake.
                    byte[] hello = new byte[6];
                    await stream.ReadExactlyAsync(hello, token);
                    if (hello[0] != 22 || hello[1] != 3 || hello[5] != 1)
                        throw new InvalidDataException("HTTPS proxy did not receive a TLS ClientHello.");
                }
                else
                {
                    if (scheme == "socks5") await SocksAsync(stream, target, token);
                    else
                    {
                        await ExpectAsync(stream, $"CONNECT {target.Authority} HTTP/1.1", token);
                        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), token);
                    }
                    await ExpectAsync(stream, "GET /page HTTP/1.1", token);
                    string page = $"<!doctype html><title>{nonce}</title>";
                    string response = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {page.Length}\r\nConnection: close\r\n\r\n{page}";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
                }
                return;
            }
            catch (IOException) when (index < 4 && !token.IsCancellationRequested) { }
        }
    }

    // Serve only the synthetic destination locally. No network forwarding or request capture.
    private static async Task ExpectAsync(Stream stream, string expected, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
        string request = await reader.ReadLineAsync(token) ?? throw new EndOfStreamException();
        if (request != expected)
            throw new InvalidDataException("Unexpected proxy request, expected " + expected.Split(' ')[0]);
        while ((await reader.ReadLineAsync(token) ?? throw new EndOfStreamException()).Length != 0) { }
    }

    private static async Task SocksAsync(Stream stream, Uri target, CancellationToken token)
    {
        byte[] greeting = new byte[2];
        await stream.ReadExactlyAsync(greeting, token);
        var methods = new byte[greeting[1]];
        await stream.ReadExactlyAsync(methods, token);
        if (greeting[0] != 5 || !methods.Contains((byte)0)) throw new InvalidDataException("Invalid SOCKS5 greeting.");
        await stream.WriteAsync(new byte[] { 5, 0 }, token);
        byte[] connect = new byte[5];
        await stream.ReadExactlyAsync(connect, token);
        if (!connect.AsSpan().SequenceEqual(new byte[] { 5, 1, 0, 3, (byte)target.Host.Length }))
            throw new InvalidDataException("Expected SOCKS5 domain CONNECT.");
        byte[] address = new byte[connect[4] + 2];
        await stream.ReadExactlyAsync(address, token);
        if (Encoding.ASCII.GetString(address, 0, connect[4]) != target.Host || (address[^2] << 8 | address[^1]) != target.Port)
            throw new InvalidDataException("Unexpected SOCKS5 destination.");
        await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 80 }, token);
    }
}
