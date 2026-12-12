using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Desktop.Extensions;

public sealed record StoreOpenRequest(string Alias);
public sealed record StoreToken(string Token);
public sealed record StoreKeyRequest(string Token, string Key);
public sealed record StoreSetRequest(string Token, string Key, JsonElement Value);
public sealed record StoreGetResult(bool Exists, JsonElement? Value);

public sealed class SharedStorePlugin(string id, SharedJsonStores stores) : IDesktopPlugin
{
    private readonly DocumentResources<SharedStoreLease> resources = new();
    public string Id { get; } = PluginIds.Validate(id);
    public void Register(DesktopPluginRegistration registration)
    {
        var endpoints = registration.Endpoints;
        endpoints.Add(Id + ".open", SharedStoreJson.Default.StoreOpenRequest, SharedStoreJson.Default.StoreToken, async (request, context, token) =>
        {
            var lease = await stores.OpenAsync(request.Alias, token).ConfigureAwait(false);
            try { return new(resources.Add(() => lease, context)); }
            catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
        });
        endpoints.Add(Id + ".get", SharedStoreJson.Default.StoreKeyRequest, SharedStoreJson.Default.StoreGetResult, async (request, context, token) =>
        {
            var snapshot = await resources.Get(request.Token, context).SnapshotAsync(token).ConfigureAwait(false);
            return snapshot.TryGetProperty(request.Key, out var value) ? new(true, value.Clone()) : new(false, null);
        });
        endpoints.Add(Id + ".set", SharedStoreJson.Default.StoreSetRequest, SharedStoreJson.Default.Boolean,
            async (request, context, token) => { await resources.Get(request.Token, context).SetAsync(request.Key, request.Value, token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".delete", SharedStoreJson.Default.StoreKeyRequest, SharedStoreJson.Default.Boolean,
            async (request, context, token) => await resources.Get(request.Token, context).DeleteAsync(request.Key, token).ConfigureAwait(false));
        endpoints.Add(Id + ".snapshot", SharedStoreJson.Default.StoreToken, SharedStoreJson.Default.JsonElement,
            async (request, context, token) => await resources.Get(request.Token, context).SnapshotAsync(token).ConfigureAwait(false));
        endpoints.Add(Id + ".keys", SharedStoreJson.Default.StoreToken, SharedStoreJson.Default.StringArray,
            async (request, context, token) => (await resources.Get(request.Token, context).SnapshotAsync(token).ConfigureAwait(false)).EnumerateObject().Select(property => property.Name).ToArray());
        endpoints.Add(Id + ".clear", SharedStoreJson.Default.StoreToken, SharedStoreJson.Default.Boolean,
            async (request, context, token) => { await resources.Get(request.Token, context).ClearAsync(token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".reset", SharedStoreJson.Default.StoreToken, SharedStoreJson.Default.Boolean,
            async (request, context, token) => { await resources.Get(request.Token, context).ResetAsync(token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".save", SharedStoreJson.Default.StoreToken, SharedStoreJson.Default.Boolean,
            async (request, context, token) => { await resources.Get(request.Token, context).FlushAsync(token).ConfigureAwait(false); return true; });
        endpoints.Add(Id + ".status", SharedStoreJson.Default.StoreToken, SharedStoreJson.Default.SharedStoreStatus,
            async (request, context, token) => await resources.Get(request.Token, context).StatusAsync(token).ConfigureAwait(false));
        endpoints.Add(Id + ".close", SharedStoreJson.Default.StoreToken, SharedStoreJson.Default.Boolean,
            async (request, context, token) => { token.ThrowIfCancellationRequested(); await resources.RemoveAsync(request.Token, context).ConfigureAwait(false); return true; });
    }
    public ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation) => ValueTask.CompletedTask;
    public async ValueTask StopAsync(CancellationToken cancellation)
    {
        try { await resources.DisposeAsync().ConfigureAwait(false); }
        finally { await stores.DisposeAsync().ConfigureAwait(false); }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StoreOpenRequest))]
[JsonSerializable(typeof(StoreToken))]
[JsonSerializable(typeof(StoreKeyRequest))]
[JsonSerializable(typeof(StoreSetRequest))]
[JsonSerializable(typeof(StoreGetResult))]
[JsonSerializable(typeof(SharedStoreStatus))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string[]))]
internal partial class SharedStoreJson : JsonSerializerContext;
