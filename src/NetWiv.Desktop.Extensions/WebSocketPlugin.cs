using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Net.WebSockets;

namespace NetWiv.Desktop.Extensions;

public sealed record SocketConnectRequest(Uri Destination);
public sealed record SocketLease(string Token);
public sealed record SocketSendRequest(string Token, byte[] Data, bool Text = false);
public sealed record SocketMessage(string Kind, byte[] Data, int? CloseStatus = null, bool EndOfMessage = true);

/// <summary>Opaque socket leases are bound to the authenticated webview and document, and revoked on navigation.</summary>
public sealed class WebSocketPlugin : IDesktopPlugin
{
    private readonly Uri[] origins;
    private readonly int maximumBytes;
    private readonly int maximumConnections;
    private readonly object gate = new();
    private readonly Dictionary<string, Resource> resources = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource lifetime = new();
    private bool stopped;
    private int connecting;
    private TaskCompletionSource? connectionsDrained;
    public WebSocketPlugin(string id, IEnumerable<Uri> allowedOrigins, int maximumMessageBytes = 1024 * 1024, int maximumConnections = 16)
    {
        Id = PluginIds.Validate(id);
        ArgumentNullException.ThrowIfNull(allowedOrigins);
        origins = allowedOrigins.ToArray();
        if (origins.Any(origin => !origin.IsAbsoluteUri || origin.Scheme is not ("ws" or "wss") || origin.UserInfo.Length != 0
            || string.IsNullOrEmpty(origin.Host) || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0))
            throw new ArgumentException("Exact WebSocket origins are required.", nameof(allowedOrigins));
        if (maximumMessageBytes <= 0 || maximumConnections <= 0) throw new ArgumentOutOfRangeException(nameof(maximumMessageBytes));
        (maximumBytes, this.maximumConnections) = (maximumMessageBytes, maximumConnections);
    }
    public string Id { get; }
    internal static bool CapacityReached(int published, int pending, int maximum) => (long)published + pending >= maximum;
    public void Register(DesktopPluginRegistration registration)
    {
        registration.Endpoints.Add(Id + ".connect", ExtensionJson.Default.SocketConnectRequest, ExtensionJson.Default.SocketLease, ConnectAsync);
        registration.Endpoints.Add(Id + ".send", ExtensionJson.Default.SocketSendRequest, ExtensionJson.Default.Boolean, async (request, context, token) =>
        {
            var resource = Get(request.Token, context);
            await resource.Socket.SendAsync(request.Data, request.Text ? WebSocketMessageType.Text : WebSocketMessageType.Binary, token).ConfigureAwait(false);
            return true;
        });
        registration.Endpoints.AddStream(Id + ".receive", ExtensionJson.Default.SocketLease, ExtensionJson.Default.SocketMessage, ReceiveAsync);
        registration.Endpoints.Add(Id + ".close", ExtensionJson.Default.SocketLease, ExtensionJson.Default.Boolean, async (request, context, token) =>
        {
            var resource = Get(request.Token, context);
            try { await resource.Socket.CloseAsync(token).ConfigureAwait(false); }
            finally { await RemoveAsync(request.Token, resource).ConfigureAwait(false); }
            return true;
        });
    }
    private async ValueTask<SocketLease> ConnectAsync(SocketConnectRequest request, EndpointContext context, CancellationToken cancellation)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            if (CapacityReached(resources.Count, connecting, maximumConnections)) throw new InvalidOperationException("The socket connection limit was reached.");
            if (connecting++ == 0) connectionsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        ScopedWebSocket? socket = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, context.DocumentLifetime, lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            socket = await ScopedWebSocket.ConnectAsync(origins, request.Destination, maximumBytes, timeout.Token).ConfigureAwait(false);
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var resource = new Resource(socket, context);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(stopped, this);
                timeout.Token.ThrowIfCancellationRequested();
                resources.Add(key, resource);
                resource.Revocation = context.DocumentLifetime.Register(() => _ = RemoveAsync(key, resource));
                socket = null;
            }
            return new(key);
        }
        finally
        {
            if (socket is not null) await socket.DisposeAsync().ConfigureAwait(false);
            lock (gate) if (--connecting == 0) connectionsDrained!.TrySetResult();
        }
    }
    private Resource Get(string key, EndpointContext context)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            if (!resources.TryGetValue(key, out var resource) || resource.Context.WindowId != context.WindowId || resource.Context.WebViewId != context.WebViewId
                || resource.Context.DocumentEpoch != context.DocumentEpoch || !ScopedHttpClient.SameOrigin(resource.Context.Origin, context.Origin)
                || resource.Context.DocumentLifetime.IsCancellationRequested || context.DocumentLifetime.IsCancellationRequested)
                throw new UnauthorizedAccessException("The socket lease is not owned by this document.");
            return resource;
        }
    }
    private async IAsyncEnumerable<SocketMessage> ReceiveAsync(SocketLease lease, EndpointContext context,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        var resource = Get(lease.Token, context);
        if (Interlocked.Exchange(ref resource.Reading, 1) != 0) throw new InvalidOperationException("The socket lease already has a receiver.");
        try
        {
            while (true)
            {
                var message = await resource.Socket.ReceiveAsync(cancellation).ConfigureAwait(false);
                var kind = message.Type switch { WebSocketMessageType.Text => "text", WebSocketMessageType.Binary => "binary", _ => "close" };
                if (message.Data.Length == 0) yield return new(kind, [], message.CloseStatus is { } status ? (int)status : null);
                else for (var offset = 0; offset < message.Data.Length; offset += 32768)
                    yield return new(kind, message.Data.AsSpan(offset, Math.Min(32768, message.Data.Length - offset)).ToArray(),
                        EndOfMessage: offset + 32768 >= message.Data.Length);
                if (message.Type == WebSocketMessageType.Close) yield break;
            }
        }
        finally { await RemoveAsync(lease.Token, resource).ConfigureAwait(false); }
    }
    private async ValueTask RemoveAsync(string key, Resource expected)
    {
        lock (gate)
        {
            if (!resources.TryGetValue(key, out var current) || !ReferenceEquals(expected, current)) return;
            resources.Remove(key);
        }
        // Unregister avoids waiting for the callback that is currently revoking this very resource.
        expected.Revocation.Unregister();
        await expected.Socket.DisposeAsync().ConfigureAwait(false);
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public async ValueTask StopAsync(CancellationToken cancellation)
    {
        KeyValuePair<string, Resource>[] snapshot;
        Task pendingConnections;
        lock (gate) { stopped = true; snapshot = resources.ToArray(); pendingConnections = connectionsDrained?.Task ?? Task.CompletedTask; }
        lifetime.Cancel();
        foreach (var resource in snapshot) await RemoveAsync(resource.Key, resource.Value).ConfigureAwait(false);
        await pendingConnections.ConfigureAwait(false);
    }
    private sealed class Resource(ScopedWebSocket socket, EndpointContext context)
    {
        internal ScopedWebSocket Socket { get; } = socket;
        internal EndpointContext Context { get; } = context;
        internal CancellationTokenRegistration Revocation;
        internal int Reading;
    }
}
