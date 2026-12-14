using System.Buffers;
using System.Text.Json;

namespace NetWiv.Desktop.Extensions;

public sealed record SharedStoreDefinition(ScopedFileSystem Files, string Path, JsonElement Initial, TimeSpan? AutoSaveInterval = null);
public sealed record SharedStoreStatus(bool Dirty, bool SaveFailed);

/// <summary>Host-declared aliases share one in-memory state per file. Final release flushes; no guest-supplied paths are accepted.</summary>
public sealed class SharedJsonStores : IAsyncDisposable
{
    private readonly IReadOnlyDictionary<string, SharedStoreDefinition> definitions;
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1);
    private readonly object disposalGate = new();
    private bool disposed;
    private Task? disposal;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    public SharedJsonStores(IReadOnlyDictionary<string, SharedStoreDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var snapshot = new Dictionary<string, SharedStoreDefinition>(StringComparer.Ordinal);
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var pair in definitions)
        {
            PluginIds.Validate(pair.Key);
            if (pair.Value.Initial.ValueKind != JsonValueKind.Object) throw new ArgumentException("Store defaults must be JSON objects.", nameof(definitions));
            if (pair.Value.AutoSaveInterval is { } interval && (interval <= TimeSpan.Zero || interval.TotalMilliseconds > uint.MaxValue - 1))
                throw new ArgumentException("Autosave intervals must be positive supported timer intervals.", nameof(definitions));
            var full = pair.Value.Files.Resolve(pair.Value.Path, FilePermissions.Read | FilePermissions.Write);
            if (!paths.Add(full)) throw new ArgumentException("Declare one alias per file to preserve shared mutation ownership.", nameof(definitions));
            snapshot.Add(pair.Key, pair.Value with { Initial = pair.Value.Initial.Clone() });
        }
        this.definitions = snapshot;
    }
    public async Task<SharedStoreLease> OpenAsync(string alias, CancellationToken cancellation = default)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!definitions.TryGetValue(alias, out var definition)) throw new UnauthorizedAccessException("The store alias is not declared by the host.");
            if (!entries.TryGetValue(alias, out var entry))
            {
                var state = new SharedStoreState(definition, Clock);
                await state.InitializeAsync(cancellation).ConfigureAwait(false);
                entry = new(state);
                entries.Add(alias, entry);
            }
            entry.References++;
            return new(entry.State, () => ReleaseAsync(alias, entry));
        }
        finally { gate.Release(); }
    }
    private async ValueTask ReleaseAsync(string alias, Entry expected)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!entries.TryGetValue(alias, out var current) || !ReferenceEquals(current, expected)) return;
            if (--current.References != 0) return;
            // On failure retain the unsaved state for a later host-open/flush retry.
            await current.State.FlushAsync().ConfigureAwait(false);
            await current.State.DisposeAsync().ConfigureAwait(false);
            entries.Remove(alias);
        }
        finally { gate.Release(); }
    }
    public ValueTask DisposeAsync() { lock (disposalGate) return new(disposal ??= DisposeCoreAsync()); }
    private async Task DisposeCoreAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            List<Exception>? failures = null;
            foreach (var entry in entries.Values)
            {
                try { await entry.State.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { (failures ??= []).Add(error); }
            }
            entries.Clear();
            if (failures is not null) throw new AggregateException("Shared store shutdown could not flush every snapshot.", failures);
        }
        finally { gate.Release(); }
    }
    private sealed class Entry(SharedStoreState state)
    {
        internal SharedStoreState State { get; } = state;
        internal int References;
    }
}

public sealed class SharedStoreLease : IAsyncDisposable
{
    private readonly SharedStoreState state;
    private readonly Func<ValueTask> release;
    private readonly object gate = new();
    private bool disposed;
    private Task? disposal;
    internal SharedStoreLease(SharedStoreState state, Func<ValueTask> release) => (this.state, this.release) = (state, release);
    private void Check() { lock (gate) ObjectDisposedException.ThrowIf(disposed, this); }
    public Task<JsonElement> SnapshotAsync(CancellationToken cancellation = default) { Check(); return state.SnapshotAsync(cancellation); }
    public Task SetAsync(string key, JsonElement value, CancellationToken cancellation = default) { Check(); return state.SetAsync(key, value, cancellation); }
    public Task<bool> DeleteAsync(string key, CancellationToken cancellation = default) { Check(); return state.DeleteAsync(key, cancellation); }
    public Task ClearAsync(CancellationToken cancellation = default) { Check(); return state.ClearAsync(cancellation); }
    public Task ResetAsync(CancellationToken cancellation = default) { Check(); return state.ResetAsync(cancellation); }
    public Task FlushAsync(CancellationToken cancellation = default) { Check(); return state.FlushAsync(cancellation); }
    internal Task NextAutosaveAsync() => state.NextAutosaveAsync();
    public Task<SharedStoreStatus> StatusAsync(CancellationToken cancellation = default) { Check(); return state.StatusAsync(cancellation); }
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is not null) return new(disposal);
            disposed = true;
            return new(disposal = ReleaseAsync());
        }
    }
    private async Task ReleaseAsync() { await Task.Yield(); await release().ConfigureAwait(false); }
}

internal sealed class SharedStoreState(SharedStoreDefinition definition, TimeProvider clock) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private Dictionary<string, JsonElement> values = new(StringComparer.Ordinal);
    private Task autosave = Task.CompletedTask;
    private bool dirty, saveFailed, disposed;
    private readonly object disposalGate = new();
    private Task? disposal;
    internal async Task InitializeAsync(CancellationToken cancellation)
    {
        JsonElement initial;
        try
        {
            using var document = JsonDocument.Parse(await definition.Files.ReadAsync(definition.Path, cancellation).ConfigureAwait(false));
            initial = document.RootElement.Clone();
        }
        catch (FileNotFoundException) { initial = definition.Initial; }
        values = Parse(initial);
        if (values.Count > 10000 || Serialize(values).Length > definition.Files.MaximumBytes) throw new IOException("The initial store snapshot exceeds its configured bound.");
        if (definition.AutoSaveInterval is { } interval) autosave = AutosaveAsync(interval);
    }
    internal async Task<JsonElement> SnapshotAsync(CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return Snapshot(values); }
        finally { gate.Release(); }
    }
    internal Task SetAsync(string key, JsonElement value, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > 1024 || value.ValueKind == JsonValueKind.Undefined) throw new ArgumentException("The store key/value is invalid.");
        return MutateAsync(copy => { copy[key] = value.Clone(); return true; }, cancellation);
    }
    internal Task<bool> DeleteAsync(string key, CancellationToken cancellation) => MutateAsync(copy => copy.Remove(key), cancellation);
    internal Task ClearAsync(CancellationToken cancellation) => MutateAsync(copy => { copy.Clear(); return true; }, cancellation);
    internal Task ResetAsync(CancellationToken cancellation) => MutateAsync(copy =>
    {
        copy.Clear();
        foreach (var pair in Parse(definition.Initial)) copy.Add(pair.Key, pair.Value);
        return true;
    }, cancellation);
    private async Task<bool> MutateAsync(Func<Dictionary<string, JsonElement>, bool> mutation, CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var copy = new Dictionary<string, JsonElement>(values, StringComparer.Ordinal);
            var changed = mutation(copy);
            if (!changed) return false;
            var bytes = Serialize(copy);
            if (copy.Count > 10000 || bytes.Length > definition.Files.MaximumBytes) throw new IOException("The store snapshot exceeds its configured bound.");
            values = copy;
            dirty = true;
            return true;
        }
        finally { gate.Release(); }
    }
    internal async Task FlushAsync(CancellationToken cancellation = default)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!dirty) return;
            try { await definition.Files.WriteAsync(definition.Path, Serialize(values), cancellation).ConfigureAwait(false); dirty = saveFailed = false; }
            catch { saveFailed = true; throw; }
        }
        finally { gate.Release(); }
    }
    internal async Task<SharedStoreStatus> StatusAsync(CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return new(dirty, saveFailed); }
        finally { gate.Release(); }
    }
    private TaskCompletionSource? nextAutosave;

    internal Task NextAutosaveAsync()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (Interlocked.CompareExchange(ref nextAutosave, completion, null) ?? completion).Task;
    }

    private async Task AutosaveAsync(TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
            {
                try { await FlushAsync(lifetime.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
                catch { /* Flush records failure for explicit status/flush; future ticks can retry. */ }
                Interlocked.Exchange(ref nextAutosave, null)?.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }
    private static Dictionary<string, JsonElement> Parse(JsonElement snapshot)
    {
        if (snapshot.ValueKind != JsonValueKind.Object) throw new JsonException("A shared store snapshot must be an object.");
        return snapshot.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
    }
    private static byte[] Serialize(Dictionary<string, JsonElement> snapshot)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            foreach (var pair in snapshot) { writer.WritePropertyName(pair.Key); pair.Value.WriteTo(writer); }
            writer.WriteEndObject();
        }
        return bytes.WrittenSpan.ToArray();
    }
    private static JsonElement Snapshot(Dictionary<string, JsonElement> values)
    {
        using var document = JsonDocument.Parse(Serialize(values));
        return document.RootElement.Clone();
    }
    public ValueTask DisposeAsync() { lock (disposalGate) return new(disposal ??= DisposeCoreAsync()); }
    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        lifetime.Cancel();
        await autosave.ConfigureAwait(false);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            if (dirty)
            {
                try { await definition.Files.WriteAsync(definition.Path, Serialize(values)).ConfigureAwait(false); dirty = saveFailed = false; }
                catch { saveFailed = true; throw; }
            }
        }
        finally { gate.Release(); }
    }
}
