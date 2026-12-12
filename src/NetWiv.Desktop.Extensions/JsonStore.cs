using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace NetWiv.Desktop.Extensions;

/// <summary>Explicitly scoped JSON snapshot store with serialized, atomic mutations. Use one owner per file.</summary>
public sealed class JsonStore<T> : IAsyncDisposable
{
    private readonly ScopedFileSystem files;
    private readonly string path;
    private readonly JsonTypeInfo<T> metadata;
    private readonly SemaphoreSlim gate = new(1);
    private readonly Func<T> initial;
    private bool disposed;

    public JsonStore(ScopedFileSystem files, string path, JsonTypeInfo<T> metadata, Func<T> initial)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(initial);
        files.Resolve(path, FilePermissions.Read | FilePermissions.Write);
        (this.files, this.path, this.metadata, this.initial) = (files, path, metadata, initial);
    }

    public async Task<T> LoadAsync(CancellationToken cancellation = default)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try { ObjectDisposedException.ThrowIf(disposed, this); return await ReadAsync(cancellation).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public async Task<T> UpdateAsync(Func<T, T> update, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var value = update(await ReadAsync(cancellation).ConfigureAwait(false));
            await files.WriteAsync(path, JsonSerializer.SerializeToUtf8Bytes(value, metadata), cancellation).ConfigureAwait(false);
            // Return a snapshot independent of the caller's mutable object.
            return JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(value, metadata), metadata)!;
        }
        finally { gate.Release(); }
    }

    private async Task<T> ReadAsync(CancellationToken cancellation)
    {
        try { return JsonSerializer.Deserialize(await files.ReadAsync(path, cancellation).ConfigureAwait(false), metadata)
            ?? throw new JsonException("The store snapshot cannot be null."); }
        catch (FileNotFoundException) { return initial(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { disposed = true; }
        finally { gate.Release(); }
    }
}
