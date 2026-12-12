using System.Net.WebSockets;

namespace NetWiv.Desktop.Extensions;

public sealed record WebSocketMessage(WebSocketMessageType Type, byte[] Data, WebSocketCloseStatus? CloseStatus = null);

/// <summary>One socket per owned lease. Explicit origins, bounded messages and awaited writes provide backpressure.</summary>
public sealed class ScopedWebSocket : IAsyncDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly HttpMessageInvoker transport = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, Credentials = null });
    private readonly SemaphoreSlim send = new(1);
    private readonly SemaphoreSlim receive = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly int maximumBytes;
    private int disposed;
    private ScopedWebSocket(int maximumBytes) => this.maximumBytes = maximumBytes;

    public static async Task<ScopedWebSocket> ConnectAsync(IEnumerable<Uri> allowedOrigins, Uri destination,
        int maximumMessageBytes = 1024 * 1024, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        if (maximumMessageBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumMessageBytes));
        var origins = allowedOrigins.ToArray();
        if (origins.Any(origin => !origin.IsAbsoluteUri || origin.Scheme is not ("ws" or "wss") || origin.UserInfo.Length != 0
            || string.IsNullOrEmpty(origin.Host) || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0))
            throw new ArgumentException("Exact WebSocket origins are required.", nameof(allowedOrigins));
        if (!destination.IsAbsoluteUri || destination.UserInfo.Length != 0 || destination.Fragment.Length != 0
            || !origins.Any(origin => ScopedHttpClient.SameOrigin(origin, destination))) throw new UnauthorizedAccessException("The socket origin is not granted.");
        var result = new ScopedWebSocket(maximumMessageBytes);
        try { await result.socket.ConnectAsync(destination, result.transport, cancellation).ConfigureAwait(false); return result; }
        catch { await result.DisposeAsync().ConfigureAwait(false); throw; }
    }
    public async Task SendAsync(ReadOnlyMemory<byte> message, WebSocketMessageType type, CancellationToken cancellation = default)
    {
        if (type is not (WebSocketMessageType.Text or WebSocketMessageType.Binary)) throw new ArgumentOutOfRangeException(nameof(type));
        if (message.Length > maximumBytes) throw new IOException("The WebSocket message exceeds the configured limit.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        await send.WaitAsync(linked.Token).ConfigureAwait(false);
        try { await socket.SendAsync(message, type, true, linked.Token).ConfigureAwait(false); }
        catch { socket.Abort(); throw; }
        finally { send.Release(); }
    }
    public async Task<WebSocketMessage> ReceiveAsync(CancellationToken cancellation = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        await receive.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            using var body = new MemoryStream();
            var buffer = new byte[Math.Min(maximumBytes, 8192)];
            while (true)
            {
                var item = await socket.ReceiveAsync(buffer.AsMemory(), linked.Token).ConfigureAwait(false);
                if (item.MessageType == WebSocketMessageType.Close) return new(item.MessageType, [], socket.CloseStatus);
                if (body.Length + item.Count > maximumBytes) throw new IOException("The WebSocket message exceeds the configured limit.");
                await body.WriteAsync(buffer.AsMemory(0, item.Count), linked.Token).ConfigureAwait(false);
                if (item.EndOfMessage) return new(item.MessageType, body.ToArray());
            }
        }
        catch { socket.Abort(); throw; }
        finally { receive.Release(); }
    }
    public async Task CloseAsync(CancellationToken cancellation = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        await send.WaitAsync(linked.Token).ConfigureAwait(false);
        try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", linked.Token).ConfigureAwait(false); }
        finally { send.Release(); }
    }
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            lifetime.Cancel();
            socket.Abort();
            socket.Dispose();
            transport.Dispose();
            // Semaphores/CTS stay valid while cancelled operations finish.
        }
        return ValueTask.CompletedTask;
    }
}
