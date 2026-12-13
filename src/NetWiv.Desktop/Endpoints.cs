using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Runtime.CompilerServices;

namespace NetWiv.Desktop;

/// <summary>Identity and lifetime supplied by the host for one admitted call.</summary>
public sealed record EndpointContext(string WindowId, Uri Origin, string DocumentEpoch)
{
    /// <summary>Identifies the originating WebView for document calls. The primary view uses the window ID followed by :main.</summary>
    public string WebViewId { get; init; } = WindowId + ":main";
    /// <summary>Observe this token to stop document-bound work when its owner navigates or closes.</summary>
    public CancellationToken DocumentLifetime { get; init; }
    public string? BrowserFilePath { get; internal init; }
    /// <summary>Present only for authorized managed calls without a document.</summary>
    public BackendScope? BackendScope { get; internal init; }
    public BackendResources? BackendResources { get; internal init; }
    /// <summary>True when an authorized managed backend issued the call without a document.</summary>
    public bool IsBackend => BackendScope is not null;
    internal ResponseLifetime? ResponseLifetime { get; init; }

    /// <summary>Generated streaming handlers transfer their DI scope to the response consumer.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public T RetainResponseScope<T>(T scope) where T : IAsyncDisposable
    {
        if (ResponseLifetime is null) throw new InvalidOperationException("No streaming response is active.");
        ResponseLifetime.Attach(scope);
        return scope;
    }
}

internal sealed class ResponseLifetime : IAsyncDisposable
{
    private IAsyncDisposable? scope;
    private bool closed;

    internal void Attach(IAsyncDisposable value)
    {
        lock (this)
        {
            if (closed || scope is not null) throw new InvalidOperationException("Response scope unavailable.");
            scope = value;
        }
    }

    public ValueTask DisposeAsync()
    {
        IAsyncDisposable? release;
        lock (this)
        {
            closed = true;
            release = scope;
            scope = null;
        }
        return release?.DisposeAsync() ?? default;
    }
}

/// <summary>Static registration with explicit source-generated serialization metadata.</summary>
public sealed class EndpointRegistry
{
    private readonly Dictionary<string, Endpoint> endpoints = new(StringComparer.Ordinal);
    private readonly EndpointRegistry? documentOwner;
    private bool frozen;

    internal readonly record struct JsonLimits(int RequestBytes, int ResponseBytes);
    internal const int DefaultRequestBytes = 1024 * 1024;
    internal const int DefaultResponseBytes = DefaultRequestBytes - 1024;
    internal const int MaxJsonBytes = 64 * 1024 * 1024;

    /// <summary>Configure one registered endpoint before freezing. Limits apply to JSON, not streaming bodies.</summary>
    public void SetJsonLimits(string id, int requestBytes = DefaultRequestBytes, int responseBytes = DefaultResponseBytes)
    {
        if (documentOwner is not null) throw new InvalidOperationException("Configure limits on the owning registry.");
        if (frozen) throw new InvalidOperationException("Endpoint registration is closed.");
        if (requestBytes is < 1 or > MaxJsonBytes) throw new ArgumentOutOfRangeException(nameof(requestBytes));
        if (responseBytes is < 1 or > MaxJsonBytes) throw new ArgumentOutOfRangeException(nameof(responseBytes));
        if (!endpoints.TryGetValue(id, out var endpoint)) throw new ArgumentException("Unknown endpoint.", nameof(id));
        endpoint.Limits = new(requestBytes, responseBytes);
    }

    internal IEnumerable<KeyValuePair<string, Endpoint>> CustomRequests =>
        endpoints.Where(pair => pair.Value.Limits.RequestBytes != DefaultRequestBytes);

    public EndpointRegistry() { }
    private EndpointRegistry(EndpointRegistry owner) => documentOwner = owner;

    /// <summary>Register document-bound handlers that backend grants can never expose.</summary>
    public EndpointRegistry ForDocumentsOnly() => documentOwner is null ? new(this) : this;

    /// <summary>Registers a single-response handler with explicit JSON metadata for both directions.</summary>
    public void Add<TArgs, TResult>(string id, JsonTypeInfo<TArgs> arguments, JsonTypeInfo<TResult> result,
        Func<TArgs, EndpointContext, CancellationToken, ValueTask<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(handler);
        Register(id, new Endpoint(async (json, context, cancellation) =>
        {
            var value = BoundedJson.Deserialize(json, arguments);
            var response = await handler(value!, context, cancellation).ConfigureAwait(false);
            return BoundedJson.SerializePayload(response, result, (documentOwner ?? this).endpoints[id].Limits.ResponseBytes);
        }, null, null));
    }

    /// <summary>The producer advances with document credit or after the backend consumer completes.</summary>
    public void AddStream<TArgs, TItem>(string id, JsonTypeInfo<TArgs> arguments, JsonTypeInfo<TItem> item,
        Func<TArgs, EndpointContext, CancellationToken, IAsyncEnumerable<TItem>> handler)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(handler);
        Register(id, new Endpoint(null, (json, _, context, cancellation) =>
            SerializeItems(handler(json.Deserialize(arguments)!, context, cancellation), item, cancellation), null));
    }

    /// <summary>Transfers stream ownership to the request. Document transport uses bounded chunks.</summary>
    public void AddBinary<TArgs>(string id, JsonTypeInfo<TArgs> arguments,
        Func<TArgs, EndpointContext, CancellationToken, ValueTask<Stream>> handler)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(handler);
        Register(id, new Endpoint(null, null, (json, _, context, cancellation) =>
            handler(json.Deserialize(arguments)!, context, cancellation)));
    }

    /// <summary>Consumes a borrowed upload stream. Document uploads use bounded native credit.</summary>
    public void AddUpload<TArgs, TResult>(string id, JsonTypeInfo<TArgs> arguments, JsonTypeInfo<TResult> result,
        Func<TArgs, Stream, EndpointContext, CancellationToken, ValueTask<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(handler);
        Register(id, new Endpoint(null, null, null, async (json, body, context, cancellation) =>
        {
            var response = await handler(json.Deserialize(arguments)!, body, context, cancellation).ConfigureAwait(false);
            return BoundedJson.SerializePayload(response, result, (documentOwner ?? this).endpoints[id].Limits.ResponseBytes);
        }));
    }

    /// <summary>Read a borrowed upload and yield response items under independent flow control.</summary>
    public void AddUploadStream<TArgs, TItem>(string id, JsonTypeInfo<TArgs> arguments, JsonTypeInfo<TItem> item,
        Func<TArgs, Stream, EndpointContext, CancellationToken, IAsyncEnumerable<TItem>> handler)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(handler);
        Register(id, new Endpoint(null, (json, source, context, cancellation) =>
            SerializeItems(handler(json.Deserialize(arguments)!, source!, context, cancellation), item, cancellation), null, StreamUpload: true));
    }

    /// <summary>Read a borrowed upload and return an owned binary response. Returning the upload itself is allowed.</summary>
    public void AddUploadBinary<TArgs>(string id, JsonTypeInfo<TArgs> arguments,
        Func<TArgs, Stream, EndpointContext, CancellationToken, ValueTask<Stream>> handler)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(handler);
        Register(id, new Endpoint(null, null, (json, source, context, cancellation) =>
            handler(json.Deserialize(arguments)!, source!, context, cancellation), StreamUpload: true));
    }

    public void AddBodyStream<TArgs, TItem>(string id, JsonTypeInfo<TArgs> arguments, JsonTypeInfo<TItem> item,
        Func<TArgs, ReadOnlyMemory<byte>, EndpointContext, CancellationToken, IAsyncEnumerable<TItem>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        AddUploadStream(id, arguments, item, ReadItems);
        async IAsyncEnumerable<TItem> ReadItems(TArgs args, Stream stream, EndpointContext context,
            [EnumeratorCancellation] CancellationToken token)
        {
            var body = await CollectAsync(stream, token).ConfigureAwait(false);
            await foreach (var value in handler(args, body, context, token).WithCancellation(token).ConfigureAwait(false))
                yield return value;
        }
    }

    public void AddBodyBinary<TArgs>(string id, JsonTypeInfo<TArgs> arguments,
        Func<TArgs, ReadOnlyMemory<byte>, EndpointContext, CancellationToken, ValueTask<Stream>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        AddUploadBinary(id, arguments, async (args, stream, context, token) =>
            await handler(args, await CollectAsync(stream, token).ConfigureAwait(false), context, token).ConfigureAwait(false));
    }

    /// <summary>Collect a bounded upload only after admission. Larger uploads should use AddUpload.</summary>
    public void AddBody<TArgs, TResult>(string id, JsonTypeInfo<TArgs> arguments, JsonTypeInfo<TResult> result,
        Func<TArgs, ReadOnlyMemory<byte>, EndpointContext, CancellationToken, ValueTask<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        AddUpload(id, arguments, result, async (args, stream, context, token) =>
            await handler(args, await CollectAsync(stream, token).ConfigureAwait(false), context, token).ConfigureAwait(false));
    }

    private static async ValueTask<ReadOnlyMemory<byte>> CollectAsync(Stream stream, CancellationToken token)
    {
        const int limit = 1024 * 1024;
        using var bytes = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int count;
        while ((count = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > limit) throw new PayloadTooLargeException(EndpointPayloadKind.Request, limit);
            bytes.Write(buffer, 0, count);
        }
        token.ThrowIfCancellationRequested();
        return bytes.GetBuffer().AsMemory(0, (int)bytes.Length);
    }

    public void AddBody<TResult>(string id, JsonTypeInfo<TResult> result,
        Func<ReadOnlyMemory<byte>, EndpointContext, CancellationToken, ValueTask<TResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        AddBody(id, EndpointPolicyJsonContext.Default.JsonElement, result, (args, bytes, context, token) =>
        {
            if (args.ValueKind != JsonValueKind.Object || args.EnumerateObject().Any()) throw new JsonException("Expected empty arguments.");
            return handler(bytes, context, token);
        });
    }

    private void Register(string id, Endpoint endpoint)
    {
        if (documentOwner is not null)
        {
            documentOwner.Register(id, endpoint with { DocumentOnly = true });
            return;
        }
        if (frozen) throw new InvalidOperationException("Endpoint registration is closed.");
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!endpoints.TryAdd(id, endpoint)) throw new ArgumentException("The endpoint is already registered.", nameof(id));
    }

    private static async IAsyncEnumerable<SerializedJson> SerializeItems<T>(IAsyncEnumerable<T> items,
        JsonTypeInfo<T> metadata, [EnumeratorCancellation] CancellationToken cancellation)
    {
        await foreach (var item in items.WithCancellation(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            using var payload = BoundedJson.SerializePayload(item, metadata, 256 * 1024);
            yield return payload;
        }
    }

    internal void Freeze() => frozen = true;
    internal bool TryGet(string id, out Endpoint endpoint) => endpoints.TryGetValue(id, out endpoint!);
    internal sealed record Endpoint(
        Func<JsonElement, EndpointContext, CancellationToken, ValueTask<SerializedJson>>? Invoke,
        Func<JsonElement, Stream?, EndpointContext, CancellationToken, IAsyncEnumerable<SerializedJson>>? Items,
        Func<JsonElement, Stream?, EndpointContext, CancellationToken, ValueTask<Stream>>? Binary,
        Func<JsonElement, Stream, EndpointContext, CancellationToken, ValueTask<SerializedJson>>? Upload = null,
        bool DocumentOnly = false, bool StreamUpload = false)
    {
        internal JsonLimits Limits { get; set; } = new(DefaultRequestBytes, DefaultResponseBytes);
    }
}

/// <summary>Guest calls require an explicit grant. Exact origins only; denial wins.</summary>
public sealed partial class EndpointPermissions
{
    private readonly Dictionary<string, List<Rule>> rules = new(StringComparer.Ordinal);
    private bool frozen;

    /// <summary>Permits the named operation for bundled application pages unless explicitly denied.</summary>
    public void AllowLocal(string endpoint) => Add(endpoint, null, true);
    /// <summary>Rejects the operation for local documents even when another rule permits it.</summary>
    public void DenyLocal(string endpoint) => Add(endpoint, null, false);
    /// <summary>Allows one exact scheme, host and port. Use a separate rule for a development server.</summary>
    /// <exception cref="ArgumentException">The URI includes credentials, a non-root path, a query or a fragment, or lacks a host.</exception>
    public void AllowOrigin(string endpoint, Uri origin) => Add(endpoint, ValidateOrigin(origin), true);
    /// <summary>Blocks one exact origin. A matching allow rule cannot override this denial.</summary>
    public void DenyOrigin(string endpoint, Uri origin) => Add(endpoint, ValidateOrigin(origin), false);

    private void Add(string endpoint, Uri? origin, bool allow)
    {
        if (frozen) throw new InvalidOperationException("Permission registration is closed.");
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        if (!rules.TryGetValue(endpoint, out var grants)) rules.Add(endpoint, grants = []);
        grants.Add(new(origin, allow));
    }

    private static Uri ValidateOrigin(Uri origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!origin.IsAbsoluteUri || origin.UserInfo.Length != 0 || string.IsNullOrEmpty(origin.Host)
            || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new ArgumentException("An origin must contain only scheme, host and optional port.", nameof(origin));
        return origin;
    }

    internal static bool SameOrigin(Uri first, Uri second) => first.IsAbsoluteUri && second.IsAbsoluteUri
        && first.UserInfo.Length == 0 && second.UserInfo.Length == 0
        && !string.IsNullOrEmpty(first.Host) && !string.IsNullOrEmpty(second.Host)
        && string.Equals(first.Scheme, second.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(first.IdnHost, second.IdnHost, StringComparison.OrdinalIgnoreCase)
        && first.Port == second.Port;

    internal bool Allows(string endpoint, Uri source, Uri localBase)
    {
        if (!rules.TryGetValue(endpoint, out var grants)) return false;
        var allowed = false;
        foreach (var rule in grants)
        {
            if (!SameOrigin(source, rule.Origin ?? localBase)) continue;
            if (!rule.Allow) return false;
            allowed = true;
        }
        return allowed;
    }

    internal void Freeze() => frozen = true;
    private sealed record Rule(Uri? Origin, bool Allow);
}
