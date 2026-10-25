namespace NetWiv.Desktop.Extensions;

/// <summary>A file handle owned by its original trusted scope. Serializes position mutations and bounds reads, writes and resizing.</summary>
public sealed class ScopedFileLease : IDisposable, IAsyncDisposable
{
    private readonly FileStream stream;
    private readonly int maximumBytes;
    private readonly Action<ScopedFileLease> remove;
    private readonly Action validate;
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object disposalGate = new();
    private Task? disposal;
    private bool disposed;
    internal ScopedFileLease(FileStream stream, int maximumBytes, Action<ScopedFileLease> remove, Action validate) => (this.stream, this.maximumBytes, this.remove, this.validate) = (stream, maximumBytes, remove, validate);
    internal bool Revalidate()
    {
        try { validate(); return true; }
        catch (Exception error) when (error is UnauthorizedAccessException or ObjectDisposedException) { return false; }
    }
    public Task<byte[]> ReadAsync(int count, CancellationToken cancellation = default)
    {
        if (count < 0 || count > maximumBytes) throw new ArgumentOutOfRangeException(nameof(count));
        return RunAsync(async token =>
        {
            if (count != 0 && stream.Position >= maximumBytes && stream.Length > maximumBytes) throw new IOException("The read exceeds the scoped file limit.");
            var result = new byte[(int)Math.Min(count, Math.Max(0, maximumBytes - stream.Position))];
            var read = await stream.ReadAsync(result, token).ConfigureAwait(false);
            return read == result.Length ? result : result.AsSpan(0, read).ToArray();
        }, cancellation);
    }
    public Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation = default) => RunAsync(async token =>
    {
        if (bytes.Length > maximumBytes || stream.Position > maximumBytes - (long)bytes.Length) throw new IOException("The write exceeds the scoped file limit.");
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        return true;
    }, cancellation);
    public Task<long> SeekAsync(long offset, SeekOrigin origin, CancellationToken cancellation = default) => RunAsync(token =>
    {
        if (!Enum.IsDefined(origin)) throw new ArgumentOutOfRangeException(nameof(origin));
        var absolute = checked((origin switch { SeekOrigin.Begin => 0L, SeekOrigin.Current => stream.Position, _ => stream.Length }) + offset);
        if (absolute < 0 || absolute > maximumBytes) throw new IOException("The seek exceeds the scoped file limit.");
        return Task.FromResult(stream.Seek(absolute, SeekOrigin.Begin));
    }, cancellation);
    public Task<long> GetLengthAsync(CancellationToken cancellation = default) => RunAsync(_ => Task.FromResult(stream.Length), cancellation);
    public Task SetLengthAsync(long length, CancellationToken cancellation = default) => RunAsync(_ =>
    {
        if (length < 0 || length > maximumBytes) throw new IOException("The requested length exceeds the scoped file limit.");
        stream.SetLength(length);
        return Task.FromResult(true);
    }, cancellation);
    public Task FlushAsync(CancellationToken cancellation = default) => RunAsync(async token =>
    {
        await stream.FlushAsync(token).ConfigureAwait(false);
        stream.Flush(true);
        return true;
    }, cancellation);
    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        await gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            linked.Token.ThrowIfCancellationRequested();
            validate();
            return await operation(linked.Token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (disposalGate)
        {
            if (disposal is not null) return new(disposal);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            disposal = completion.Task;
        }
        _ = DisposeCoreAsync(completion);
        return new(completion.Task);
    }
    private async Task DisposeCoreAsync(TaskCompletionSource completion)
    {
        try
        {
            lifetime.Cancel();
            await gate.WaitAsync().ConfigureAwait(false);
            try { disposed = true; await stream.DisposeAsync().ConfigureAwait(false); }
            finally { gate.Release(); remove(this); }
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
