using System.Text.Json;

namespace NetWiv.Desktop;

/// <summary>Selected allows and all applicable denies. Handlers interpret the scope values.</summary>
public sealed record BackendScope(IReadOnlyList<JsonElement> Allow, IReadOnlyList<JsonElement> Deny);

/// <summary>A session-bound snapshot issued by the host for one managed relay.</summary>
public sealed class InvokeAuthorization
{
    internal DesktopSession Session { get; }
    internal IReadOnlyDictionary<string, BackendScope> Grants { get; }
    internal InvokeAuthorization(DesktopSession session, IReadOnlyDictionary<string, BackendScope> grants)
        => (Session, Grants) = (session, grants);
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

    internal InvokeAuthorization Authorize(DesktopSession session, string[] capabilities)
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
        return new(session, grants);
    }
}

public sealed partial class DesktopSession
{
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
        => InvokeBackendAsync(authorization, endpoint, arguments, null, cancellation);

    /// <summary>Copy a binary result without buffering it. The caller owns the destination.</summary>
    public async ValueTask InvokeBinaryAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream destination, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await InvokeBackendAsync(authorization, endpoint, arguments, destination, cancellation).ConfigureAwait(false);
    }

    private async ValueTask<JsonElement> InvokeBackendAsync(InvokeAuthorization authorization, string endpoint,
        JsonElement arguments, Stream? destination, CancellationToken cancellation)
    {
        UiExecutionContext.RequireHostContext();
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        if (authorization.Session != this || !authorization.Grants.TryGetValue(endpoint, out var scope)
            || !endpoints.TryGet(endpoint, out var handler) || handler.DocumentOnly)
            throw new UnauthorizedAccessException("Backend invocation denied.");
        if (destination is null ? handler.Invoke is null : handler.Binary is null)
            throw new NotSupportedException("The endpoint does not support this response kind.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, StoppingToken);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        var snapshot = BoundedJson.Serialize(arguments, EndpointPolicyJsonContext.Default.JsonElement, 1024 * 1024);
        var resources = new BackendResources(authorization);
        var context = new EndpointContext("", BackendOrigin, "")
            { WebViewId = "", BackendScope = scope, BackendResources = resources };
        using var lease = UiExecutionContext.Constrain(() => resources.Active, token);
        Exception? failure = null;
        try
        {
            JsonElement approved;
            try { approved = await permissions.ApplyRequestPolicyAsync(endpoint, snapshot, context, token).ConfigureAwait(false); }
            catch (EndpointRequestDeniedException) { throw new UnauthorizedAccessException("Backend invocation denied."); }
            if (destination is not null)
            {
                await using var source = await handler.Binary!(approved, context, token).ConfigureAwait(false);
                await source.CopyToAsync(destination, token).ConfigureAwait(false);
                return default;
            }
            using var payload = await handler.Invoke!(approved, context, token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(payload.Utf8);
            return document.RootElement.Clone();
        }
        catch (Exception error) { failure = error; throw; }
        finally { resources.Complete(failure); }
    }
}
