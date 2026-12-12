using System.Security.Cryptography;

namespace NetWiv.Desktop.Extensions;

internal sealed class DocumentResources<T>(int maximumResources = 64) : IAsyncDisposable where T : class, IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private bool disposed;
    private Task? disposal;
    internal string Add(Func<T> create, EndpointContext context)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            context.DocumentLifetime.ThrowIfCancellationRequested();
            if (entries.Count >= maximumResources) throw new InvalidOperationException("The document resource limit was reached.");
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var entry = new Entry(create(), context);
            entries.Add(key, entry);
            entry.Revocation = context.DocumentLifetime.Register(() => _ = RemoveAsync(key, entry));
            return key;
        }
    }
    internal T Get(string key, EndpointContext context)
    {
        lock (gate) return Find(key, context).Value;
    }
    private Entry Find(string key, EndpointContext context)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!entries.TryGetValue(key, out var entry) || entry.Removing || entry.Context.WindowId != context.WindowId
            || entry.Context.WebViewId != context.WebViewId || entry.Context.DocumentEpoch != context.DocumentEpoch
            || !ScopedHttpClient.SameOrigin(entry.Context.Origin, context.Origin) || context.DocumentLifetime.IsCancellationRequested
            || entry.Context.DocumentLifetime.IsCancellationRequested)
            throw new UnauthorizedAccessException("The resource is not owned by this document.");
        return entry;
    }
    internal ValueTask RemoveAsync(string key, EndpointContext context)
    {
        Entry entry;
        lock (gate) entry = Find(key, context);
        return RemoveAsync(key, entry);
    }
    private async ValueTask RemoveAsync(string key, Entry entry)
    {
        Task cleanup;
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var current) || !ReferenceEquals(current, entry)) return;
            entry.Removing = true;
            cleanup = entry.Cleanup ??= DisposeEntryAsync(entry);
        }
        try { await cleanup.ConfigureAwait(false); }
        finally
        {
            lock (gate) if (entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry)) entries.Remove(key);
        }
    }
    private static async Task DisposeEntryAsync(Entry entry)
    {
        await Task.Yield();
        entry.Revocation.Unregister();
        await entry.Value.DisposeAsync().ConfigureAwait(false);
    }
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is not null) return new(disposal);
            disposed = true;
            return new(disposal = DisposeCoreAsync(entries.ToArray()));
        }
    }
    private async Task DisposeCoreAsync(KeyValuePair<string, Entry>[] snapshot)
    {
        await Task.Yield();
        await Task.WhenAll(snapshot.Select(pair => RemoveAsync(pair.Key, pair.Value).AsTask())).ConfigureAwait(false);
    }
    private sealed class Entry(T value, EndpointContext context)
    {
        internal T Value { get; } = value;
        internal EndpointContext Context { get; } = context;
        internal bool Removing;
        internal CancellationTokenRegistration Revocation;
        internal Task? Cleanup;
    }
}
