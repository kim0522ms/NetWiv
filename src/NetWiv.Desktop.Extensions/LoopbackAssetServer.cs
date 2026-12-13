using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetWiv.Desktop.Extensions;

/// <summary>Bounded HTTP/1.1 asset transport on 127.0.0.1. No filesystem routing or IPC authority is granted.</summary>
/// <remarks>The trusted handler receives the explicitly supplied resource origin. DisposeAsync cancels and drains all clients.</remarks>
public sealed class LoopbackAssetServer : IAsyncDisposable
{
    private const int MaximumHeaderBytes = 16384;
    private readonly TcpListener listener;
    private readonly Func<ResourceRequest, CancellationToken, ValueTask<ResourceResponse>> assets;
    private readonly Uri resourceOrigin;
    private readonly int maximumResponseBytes;
    private readonly SemaphoreSlim slots;
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly HashSet<Task> clients = [];
    private readonly Task accepting;
    private Task? disposal;
    public Uri BaseUri { get; }
    public Task Completion => accepting;

    public LoopbackAssetServer(Func<ResourceRequest, CancellationToken, ValueTask<ResourceResponse>> assets,
        Uri resourceOrigin, int port = 0, int maximumClients = 32, int maximumResponseBytes = 16 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(resourceOrigin);
        if (!resourceOrigin.IsAbsoluteUri || resourceOrigin.UserInfo.Length != 0 || string.IsNullOrEmpty(resourceOrigin.Host) ||
            resourceOrigin.AbsolutePath != "/" || resourceOrigin.Query.Length != 0 || resourceOrigin.Fragment.Length != 0)
            throw new ArgumentException("The resource origin must contain only scheme, host and optional port.", nameof(resourceOrigin));
        if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (maximumClients is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(maximumClients));
        if (maximumResponseBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumResponseBytes));
        (this.assets, this.resourceOrigin, this.maximumResponseBytes) = (assets, resourceOrigin, maximumResponseBytes);
        slots = new(maximumClients, maximumClients);
        listener = new(IPAddress.Loopback, port);
        listener.Start(maximumClients);
        var actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        BaseUri = new("http://127.0.0.1:" + actualPort.ToString(CultureInfo.InvariantCulture) + "/");
        accepting = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stopping.Token).ConfigureAwait(false);
                if (!slots.Wait(0)) { client.Dispose(); continue; }
                var task = RunClientAsync(client);
                lock (gate) clients.Add(task);
                _ = task.ContinueWith(completed =>
                {
                    lock (gate) clients.Remove(completed);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (SocketException) when (stopping.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (stopping.IsCancellationRequested) { }
    }

    private async Task RunClientAsync(TcpClient client)
    {
        try { await ServeAsync(client).ConfigureAwait(false); }
        finally { slots.Release(); }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            try
            {
                var stream = client.GetStream();
                var header = await ReadHeaderAsync(stream, token).ConfigureAwait(false);
                if (header is null) return;
                var lines = header.Split("\r\n", StringSplitOptions.None);
                var requestLine = lines[0].Split(' ');
                if (requestLine.Length != 3 || requestLine[2] != "HTTP/1.1")
                { await ErrorAsync(stream, 400, token).ConfigureAwait(false); return; }
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (var index = 1; index < lines.Length; index++)
                {
                    if (lines[index].Length == 0) continue;
                    var colon = lines[index].IndexOf(':');
                    if (colon <= 0 || headers.Count == 64 || !HeaderName(lines[index][..colon]) || !HeaderValue(lines[index][(colon + 1)..]) ||
                        !headers.TryAdd(lines[index][..colon], lines[index][(colon + 1)..].Trim()))
                    { await ErrorAsync(stream, 400, token).ConfigureAwait(false); return; }
                }
                if (!headers.TryGetValue("Host", out var host) || host != BaseUri.Authority ||
                    headers.TryGetValue("Origin", out var origin) && origin != BaseUri.GetLeftPart(UriPartial.Authority))
                { await ErrorAsync(stream, 403, token).ConfigureAwait(false); return; }
                if (headers.ContainsKey("Transfer-Encoding") || headers.TryGetValue("Content-Length", out var length) && length != "0")
                { await ErrorAsync(stream, 400, token).ConfigureAwait(false); return; }
                if (requestLine[0] is not ("GET" or "HEAD"))
                { await ErrorAsync(stream, 405, token).ConfigureAwait(false); return; }
                if (!Target(requestLine[1], out var target))
                { await ErrorAsync(stream, 400, token).ConfigureAwait(false); return; }
                ResourceResponse? response = null;
                try
                {
                    response = await assets(new(new Uri(resourceOrigin, target), requestLine[0], headers.ToArray(), ReadOnlyMemory<byte>.Empty), token).ConfigureAwait(false);
                    if (response is null || response.Status is < 200 or > 599 || response.BodyLength > maximumResponseBytes || !ResponseHeaders(response))
                        throw new InvalidDataException("The asset response is invalid or exceeds its configured bound.");
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    if (response?.BodyStream is { } invalid) await invalid.DisposeAsync().ConfigureAwait(false);
                    await ErrorAsync(stream, 500, token).ConfigureAwait(false);
                    return;
                }
                await using var body = response.BodyStream;
                await WriteAsync(stream, response, requestLine[0] == "HEAD", token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private static async Task<string?> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[MaximumHeaderBytes];
        var count = 0;
        // Stop exactly at the header boundary: request bodies are never buffered or dispatched.
        while (count < buffer.Length)
        {
            if (await stream.ReadAsync(buffer.AsMemory(count, 1), token).ConfigureAwait(false) == 0) return null;
            var value = buffer[count++];
            if (value is < 32 and not 9 and not 10 and not 13 || value > 126) return null;
            if (count >= 4 && buffer[count - 4] == 13 && buffer[count - 3] == 10 && buffer[count - 2] == 13 && buffer[count - 1] == 10)
                return Encoding.ASCII.GetString(buffer, 0, count - 4);
        }
        return null;
    }

    private static bool Target(string value, out string target)
    {
        target = value;
        if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal) || value.IndexOfAny(['\\', '#', '\0']) >= 0 ||
            value.Contains("%2f", StringComparison.OrdinalIgnoreCase) || value.Contains("%5c", StringComparison.OrdinalIgnoreCase) ||
            value.Contains("%00", StringComparison.OrdinalIgnoreCase)) return false;
        var path = value.Split('?')[0];
        for (var index = 0; index < path.Length; index++)
            if (path[index] == '%' && (index + 2 >= path.Length || !Uri.IsHexDigit(path[index + 1]) || !Uri.IsHexDigit(path[index + 2]))) return false;
        return !Uri.UnescapeDataString(path).Split('/').Any(segment => segment is "." or "..");
    }

    private static bool HeaderName(string name) => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool HeaderValue(string value) => value.All(c => c is >= ' ' and <= '~' || c == '\t');
    private static bool ResponseHeaders(ResourceResponse response)
    {
        if (string.IsNullOrWhiteSpace(response.ContentType) || response.ContentType.Length > 1024 || !HeaderValue(response.ContentType)) return false;
        if (response.Headers?.Count > 64) return false;
        var size = response.ContentType.Length;
        foreach (var header in response.Headers ?? [])
        {
            if (header.Key.Length > 256 || header.Value.Length > 8192 || !HeaderName(header.Key) || !HeaderValue(header.Value)) return false;
            size += header.Key.Length + header.Value.Length + 4;
            if (size > MaximumHeaderBytes) return false;
        }
        return true;
    }
    private static Task ErrorAsync(Stream stream, int status, CancellationToken token) => WriteAsync(stream,
        new(status, "text/plain; charset=utf-8", ReadOnlyMemory<byte>.Empty,
            status == 405 ? [new("Allow", "GET, HEAD")] : []), false, token);

    private static async Task WriteAsync(Stream stream, ResourceResponse response, bool head, CancellationToken token)
    {
        var builder = new StringBuilder("HTTP/1.1 ").Append(response.Status).Append(" Response\r\nContent-Type: ")
            .Append(response.ContentType).Append("\r\nContent-Length: ").Append(response.RepresentationLength(head).ToString(CultureInfo.InvariantCulture))
            .Append("\r\nConnection: close\r\n");
        foreach (var header in response.Headers ?? [])
            if (!header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                !header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) && !header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                builder.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        builder.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()), token).ConfigureAwait(false);
        if (head) return;
        if (response.BodyStream is null) await stream.WriteAsync(response.Body, token).ConfigureAwait(false);
        else await response.CopyStreamAsync(stream.WriteAsync, token).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) return new(disposal ??= DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        listener.Stop();
        try { await accepting.ConfigureAwait(false); }
        finally
        {
            Task[] pending;
            lock (gate) pending = clients.ToArray();
            await Task.WhenAll(pending).ConfigureAwait(false);
            stopping.Dispose();
            slots.Dispose();
        }
    }
}
