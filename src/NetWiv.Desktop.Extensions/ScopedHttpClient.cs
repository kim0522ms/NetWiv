using System.Net;

namespace NetWiv.Desktop.Extensions;

public sealed record HttpResult(HttpStatusCode Status, Uri Destination, IReadOnlyDictionary<string, string[]> Headers, byte[] Body);

/// <summary>Exact host-granted origins, explicit redirects and bounded request/response bodies. No automatic cookies or credentials.</summary>
public sealed partial class ScopedHttpClient : IDisposable
{
    private readonly HttpClient client;
    private readonly Uri[] origins;
    private readonly int maximumBytes;
    private readonly int maximumRedirects;
    private readonly TimeSpan timeout;
    private readonly CancellationTokenSource lifetime = new();
    private int disposed;

    public ScopedHttpClient(IEnumerable<Uri> origins, int maximumBytes = 16 * 1024 * 1024,
        int maximumRedirects = 5, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(origins);
        this.origins = origins.Select(ValidateOrigin).ToArray();
        if (maximumBytes <= 0 || maximumRedirects < 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        this.maximumBytes = maximumBytes;
        this.maximumRedirects = maximumRedirects;
        this.timeout = timeout ?? TimeSpan.FromSeconds(60);
        if (this.timeout <= TimeSpan.Zero || this.timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, Credentials = null })
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<HttpResult> SendAsync(HttpMethod method, Uri destination, ReadOnlyMemory<byte> body = default,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellation = default)
    {
        await using var response = await SendStreamingAsync(method, destination, body, headers, cancellation).ConfigureAwait(false);
        return await BufferAsync(response, cancellation).ConfigureAwait(false);
    }

    /// <summary>Returns at response headers. The caller owns the response until its body is consumed or disposed.</summary>
    public async Task<ScopedHttpResponse> SendStreamingAsync(HttpMethod method, Uri destination, ReadOnlyMemory<byte> body = default,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellation = default)
    {
        var operation = CreateOperation(cancellation);
        try { return await OpenStreamingCoreAsync(method, destination, body, headers, operation).ConfigureAwait(false); }
        catch { operation.Dispose(); throw; }
    }

    internal Action<CancellationTokenSource, TimeSpan> ScheduleTimeout { get; init; } =
        static (operation, duration) => operation.CancelAfter(duration);

    private CancellationTokenSource CreateOperation(CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        ScheduleTimeout(operation, timeout);
        return operation;
    }

    private async Task<ScopedHttpResponse> OpenStreamingCoreAsync(HttpMethod method, Uri destination, ReadOnlyMemory<byte> body,
        IReadOnlyDictionary<string, string>? headers, CancellationTokenSource operation)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (body.Length > maximumBytes) throw new IOException("The request body exceeds the configured limit.");
        var payload = body.ToArray();
        var exchange = await OpenResponseAsync(method, destination,
            () => payload.Length == 0 ? null : new ByteArrayContent(payload), headers, operation.Token).ConfigureAwait(false);
        try
        {
            if (exchange.Response.Content.Headers.ContentLength > maximumBytes) throw new IOException("The response exceeds the configured limit.");
            var stream = await exchange.Response.Content.ReadAsStreamAsync(operation.Token).ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            return new(exchange.Response, exchange.Destination, stream, maximumBytes, operation);
        }
        catch { exchange.Response.Dispose(); throw; }
    }

    private async Task<HttpResult> BufferAsync(ScopedHttpResponse response, CancellationToken cancellation) =>
        new(response.Status, response.Destination, response.Headers,
            await BoundedIO.ReadAsync(response.Body, maximumBytes, cancellation).ConfigureAwait(false));

    private async Task<(HttpResponseMessage Response, Uri Destination)> OpenResponseAsync(HttpMethod method, Uri destination,
        Func<HttpContent?> content, IReadOnlyDictionary<string, string>? headers, CancellationToken cancellation)
    {
        var forwarded = headers is null ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        var sendContent = true;
        for (var redirect = 0; ; redirect++)
        {
            CheckDestination(destination);
            using var request = new HttpRequestMessage(method, destination);
            if (sendContent) request.Content = content();
            foreach (var header in forwarded)
            {
                if (header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Host, length and cookie headers are controlled by the transport.", nameof(headers));
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                {
                    request.Content ??= new ByteArrayContent([]);
                    if (!request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value)) throw new ArgumentException("The header is invalid.", nameof(headers));
                }
            }
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                using var redirectResponse = response;
                if (redirect == maximumRedirects) throw new HttpRequestException("The redirect limit was exceeded.");
                var next = location.IsAbsoluteUri ? location : new Uri(destination, location);
                CheckDestination(next);
                if (!SameOrigin(destination, next))
                {
                    forwarded.Remove("Authorization");
                    forwarded.Remove("Proxy-Authorization");
                }
                if ((response.StatusCode == HttpStatusCode.SeeOther && method != HttpMethod.Head)
                    || ((int)response.StatusCode is 301 or 302 && method == HttpMethod.Post))
                {
                    method = HttpMethod.Get;
                    sendContent = false;
                    foreach (var key in forwarded.Keys.Where(key => key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)).ToArray()) forwarded.Remove(key);
                }
                destination = next;
                continue;
            }
            return (response, destination);
        }
    }

    public async Task<HttpResult> UploadAsync(HttpMethod method, Uri destination, Stream source,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellation = default)
    {
        var operation = CreateOperation(cancellation);
        ScopedHttpResponse? response = null;
        try
        {
            CheckDestination(destination);
            ArgumentNullException.ThrowIfNull(source);
            var body = await BoundedIO.ReadAsync(source, maximumBytes, operation.Token).ConfigureAwait(false);
            response = await OpenStreamingCoreAsync(method, destination, body, headers, operation).ConfigureAwait(false);
            return await BufferAsync(response, cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (response is null) operation.Dispose();
            else await response.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void CheckDestination(Uri destination)
    {
        if (!destination.IsAbsoluteUri || destination.UserInfo.Length != 0 || destination.Fragment.Length != 0
            || !origins.Any(origin => SameOrigin(origin, destination)))
            throw new UnauthorizedAccessException("The destination is outside the host-granted origins.");
    }
    internal static bool SameOrigin(Uri first, Uri second) => first.IsAbsoluteUri && second.IsAbsoluteUri &&
        string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(first.IdnHost, second.IdnHost, StringComparison.OrdinalIgnoreCase) && first.Port == second.Port;
    internal static Uri ValidateOrigin(Uri origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!origin.IsAbsoluteUri || origin.Scheme is not ("http" or "https") || string.IsNullOrEmpty(origin.Host)
            || origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new ArgumentException("An exact HTTP(S) origin is required.", nameof(origin));
        return origin;
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { lifetime.Cancel(); }
        finally { client.Dispose(); lifetime.Dispose(); }
    }
}
