using System.Text.Json;

namespace NetWiv.Desktop;

/// <summary>Selected allows and all applicable denies. Handlers interpret the scope values.</summary>
public sealed record BackendScope(IReadOnlyList<JsonElement> Allow, IReadOnlyList<JsonElement> Deny);

/// <summary>A dispatcher-bound snapshot issued by the host for one managed relay.</summary>
public sealed class InvokeAuthorization
{
    internal EndpointDispatcher Dispatcher { get; }
    internal IReadOnlyDictionary<string, BackendScope> Grants { get; }
    internal InvokeAuthorization(EndpointDispatcher dispatcher, IReadOnlyDictionary<string, BackendScope> grants)
        => (Dispatcher, Grants) = (dispatcher, grants);
}

public sealed partial class EndpointPermissions
{
    private sealed record BackendRule(string Capability, string Endpoint, bool Allow, JsonElement[] Scopes);
    private readonly List<BackendRule> backendRules = [];

    public void AllowBackend(string capability, string endpoint, params JsonElement[] scopes)
        => AddBackend(capability, endpoint, true, scopes);

    /// <summary>Deny the command entirely, even for handles that omit this capability.</summary>
    public void DenyBackend(string capability, string endpoint) => AddBackend(capability, endpoint, false, []);

    /// <summary>Supply a scope restriction to every authorized handler for this endpoint.</summary>
    public void DenyBackendScope(string capability, string endpoint, JsonElement scope)
        => AddBackend(capability, endpoint, false, [scope]);

    private void AddBackend(string capability, string endpoint, bool allow, JsonElement[] scopes)
    {
        if (frozen) throw new InvalidOperationException("Permission registration is closed.");
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        ArgumentNullException.ThrowIfNull(scopes);
        backendRules.Add(new(capability, endpoint, allow, scopes.Select(scope => scope.Clone()).ToArray()));
    }

    internal InvokeAuthorization Authorize(EndpointDispatcher dispatcher, string[] capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var selected = new HashSet<string>(capabilities, StringComparer.Ordinal);
        foreach (var capability in selected)
            if (!backendRules.Any(rule => rule.Capability == capability))
                throw new ArgumentException("Unknown backend capability.", nameof(capabilities));

        var grants = new Dictionary<string, BackendScope>(StringComparer.Ordinal);
        foreach (var group in backendRules.GroupBy(rule => rule.Endpoint))
        {
            if (group.Any(rule => !rule.Allow && rule.Scopes.Length == 0)) continue;
            var allowed = group.Where(rule => rule.Allow && selected.Contains(rule.Capability)).ToArray();
            if (allowed.Length == 0) continue;
            grants.Add(group.Key, new(
                allowed.SelectMany(rule => rule.Scopes).ToList().AsReadOnly(),
                group.Where(rule => !rule.Allow).SelectMany(rule => rule.Scopes).ToList().AsReadOnly()));
        }
        return new(dispatcher, grants);
    }
}

public sealed partial class DesktopSession
{
    private readonly EndpointDispatcher endpointDispatcher;

    public InvokeAuthorization CreateInvokeAuthorization(params string[] capabilities)
        => endpointDispatcher.CreateInvokeAuthorization(capabilities);

    public ValueTask<JsonElement> InvokeAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, CancellationToken cancellation = default)
        => endpointDispatcher.InvokeAsync(authorization, endpoint, arguments, cancellation);

    public ValueTask InvokeBinaryAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream destination, CancellationToken cancellation = default)
        => endpointDispatcher.InvokeBinaryAsync(authorization, endpoint, arguments, destination, cancellation);

    public ValueTask<JsonElement> InvokeUploadAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream source, CancellationToken cancellation = default)
        => endpointDispatcher.InvokeUploadAsync(authorization, endpoint, arguments, source, cancellation);

    public ValueTask InvokeUploadBinaryAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream source, Stream destination, CancellationToken cancellation = default)
        => endpointDispatcher.InvokeUploadBinaryAsync(authorization, endpoint, arguments, source, destination, cancellation);

    public ValueTask InvokeUploadItemsAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream source, Func<JsonElement, CancellationToken, ValueTask> consume, CancellationToken cancellation = default)
        => endpointDispatcher.InvokeUploadItemsAsync(authorization, endpoint, arguments, source, consume, cancellation);

    public ValueTask InvokeItemsAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Func<JsonElement, CancellationToken, ValueTask> consume, CancellationToken cancellation = default)
        => endpointDispatcher.InvokeItemsAsync(authorization, endpoint, arguments, consume, cancellation);
}

/// <summary>Authorized transport-independent execution. Construction closes both registration tables.</summary>
public sealed partial class EndpointDispatcher : IDisposable
{
    private readonly EndpointRegistry endpoints;
    private readonly EndpointPermissions permissions;
    private readonly CancellationTokenSource? lifetime;
    internal CancellationToken StoppingToken { get; }

    public EndpointDispatcher(EndpointRegistry endpoints, EndpointPermissions permissions)
        : this(endpoints, permissions, default)
    {
        UiExecutionContext.RequireHostContext();
        endpoints.Freeze();
        permissions.Freeze();
        lifetime = new CancellationTokenSource();
        StoppingToken = lifetime.Token;
    }

    internal EndpointDispatcher(EndpointRegistry endpoints, EndpointPermissions permissions, CancellationToken stopping)
    {
        this.endpoints = endpoints ?? throw new ArgumentNullException(nameof(endpoints));
        this.permissions = permissions ?? throw new ArgumentNullException(nameof(permissions));
        StoppingToken = stopping;
    }

    private int disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { lifetime?.Cancel(); }
        finally
        {
            try { CloseBackendResources(); }
            finally { lifetime?.Dispose(); }
        }
    }

    private static readonly Uri BackendOrigin = new("netwiv://backend");

    /// <summary>Select capabilities in trusted host configuration, never from request data.</summary>
    public InvokeAuthorization CreateInvokeAuthorization(params string[] capabilities)
    {
        UiExecutionContext.RequireHostContext();
        StoppingToken.ThrowIfCancellationRequested();
        return permissions.Authorize(this, capabilities);
    }

    public ValueTask<JsonElement> InvokeAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, CancellationToken cancellation = default)
        => InvokeBackendAsync(authorization, endpoint, arguments, null, null, null, cancellation);

    /// <summary>Copy a binary result without buffering it. The caller owns the destination.</summary>
    public async ValueTask InvokeBinaryAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream destination, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await InvokeBackendAsync(authorization, endpoint, arguments, null, destination, null, cancellation).ConfigureAwait(false);
    }

    /// <summary>Consume a caller-owned body after authorization and policy approval.</summary>
    public ValueTask<JsonElement> InvokeUploadAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream source, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        return InvokeBackendAsync(authorization, endpoint, arguments, source, null, null, cancellation);
    }

    /// <summary>Await each consumer before requesting another bounded JSON item.</summary>
    public async ValueTask InvokeItemsAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Func<JsonElement, CancellationToken, ValueTask> consume, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(consume);
        await InvokeBackendAsync(authorization, endpoint, arguments, null, null, consume, cancellation).ConfigureAwait(false);
    }

    /// <summary>Exchange binary streams. Both supplied streams remain caller-owned.</summary>
    public async ValueTask InvokeUploadBinaryAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream source, Stream destination, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (ReferenceEquals(source, destination)) throw new ArgumentException("The destination must differ from the source.", nameof(destination));
        await InvokeBackendAsync(authorization, endpoint, arguments, source, destination, null, cancellation).ConfigureAwait(false);
    }

    public async ValueTask InvokeUploadItemsAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream source, Func<JsonElement, CancellationToken, ValueTask> consume, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(consume);
        await InvokeBackendAsync(authorization, endpoint, arguments, source, null, consume, cancellation).ConfigureAwait(false);
    }

    private async ValueTask<JsonElement> InvokeBackendAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream? source, Stream? destination,
        Func<JsonElement, CancellationToken, ValueTask>? consume, CancellationToken cancellation)
    {
        UiExecutionContext.RequireHostContext();
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        if (authorization.Dispatcher != this || !authorization.Grants.TryGetValue(endpoint, out var scope)
            || !endpoints.TryGet(endpoint, out var handler) || handler.DocumentOnly)
            throw new UnauthorizedAccessException("Backend invocation denied.");
        if (destination is not null ? handler.Binary is null || handler.StreamUpload != (source is not null) :
            consume is not null ? handler.Items is null || handler.StreamUpload != (source is not null) :
            source is not null ? handler.Upload is null : handler.Invoke is null)
            throw new NotSupportedException("The endpoint does not support this response kind.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, StoppingToken);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        var snapshot = BoundedJson.Serialize(arguments, EndpointPolicyJsonContext.Default.JsonElement, handler.Limits.RequestBytes);
        var resources = new BackendResources(authorization);
        var context = new EndpointContext("", BackendOrigin, "")
            { WebViewId = "", BackendScope = scope, BackendResources = resources };
        using var lease = UiExecutionContext.Constrain(() => resources.Active, token);
        Exception? failure = null;
        try
        {
            JsonElement approved;
            try { approved = await permissions.ApplyRequestPolicyAsync(endpoint, snapshot, context, token, handler.Limits.RequestBytes).ConfigureAwait(false); }
            catch (EndpointRequestDeniedException) { throw new UnauthorizedAccessException("Backend invocation denied."); }
            token.ThrowIfCancellationRequested();
            await using var lifetime = destination is not null || consume is not null ? new ResponseLifetime() : null;
            if (lifetime is not null) context = context with { ResponseLifetime = lifetime };
            if (consume is not null)
            {
                await using var items = handler.Items!(approved, source, context, token).GetAsyncEnumerator(token);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!await items.MoveNextAsync().ConfigureAwait(false)) break;
                    using var item = items.Current;
                    using var json = JsonDocument.Parse(item.Utf8);
                    await consume(json.RootElement.Clone(), token).ConfigureAwait(false);
                }
                return default;
            }
            if (destination is not null)
            {
                var result = await handler.Binary!(approved, source, context, token).ConfigureAwait(false);
                await using var owned = ReferenceEquals(result, source) ? null : result;
                await result.CopyToAsync(destination, token).ConfigureAwait(false);
                return default;
            }
            using var payload = source is null
                ? await handler.Invoke!(approved, context, token).ConfigureAwait(false)
                : await handler.Upload!(approved, source, context, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload.Utf8);
            return document.RootElement.Clone();
        }
        catch (Exception error) { failure = error; throw; }
        finally { resources.Complete(failure); }
    }
}
