using System.Collections.ObjectModel;
using System.Net;

namespace NetWiv.Desktop.Extensions;

/// <summary>An owned, single-reader response. The original operation deadline includes all body reads and consumer pauses.</summary>
public sealed class ScopedHttpResponse : IDisposable, IAsyncDisposable
{
    private readonly HttpResponseMessage response;
    private readonly CancellationTokenSource operation;
    private readonly CancellationTokenRegistration cancellation;
    private int disposed;
    private int released;

    internal ScopedHttpResponse(HttpResponseMessage response, Uri destination, Stream source, int maximumBytes,
        CancellationTokenSource operation)
    {
        this.response = response;
        this.operation = operation;
        Status = response.StatusCode;
        Destination = destination;
        Headers = new ReadOnlyDictionary<string, string[]>(response.Headers.Concat(response.Content.Headers)
            .ToDictionary(header => header.Key, header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase));
        Body = new ResponseBody(this, source, maximumBytes, operation.Token);
        // ResponseHeadersRead no longer has an HttpClient timeout. Abort the transport even if the consumer is paused.
        cancellation = operation.Token.Register(static state => ((HttpResponseMessage)state!).Dispose(), response);
    }

    public HttpStatusCode Status { get; }
    public Uri Destination { get; }
    public IReadOnlyDictionary<string, string[]> Headers { get; }
    public Stream Body { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Release(cancel: true);
    }
    private void Release(bool cancel)
    {
        if (Interlocked.Exchange(ref released, 1) != 0) return;
        cancellation.Unregister();
        try { if (cancel) operation.Cancel(); }
        finally { response.Dispose(); operation.Dispose(); }
    }
    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }

    private sealed class ResponseBody(ScopedHttpResponse owner, Stream source, int maximumBytes, CancellationToken lifetime) : Stream
    {
        private long consumed;
        private int reading;
        private bool ended;
        public override bool CanRead => Volatile.Read(ref owner.disposed) == 0;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref owner.disposed) != 0, owner);
            if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException("The response body already has a reader.");
            try
            {
                if (ended) return 0;
                lifetime.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();
                if (buffer.Length == 0) return 0;
                using var read = CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken);
                var count = await source.ReadAsync(buffer[..(int)Math.Min(buffer.Length, maximumBytes - consumed + 1)], read.Token).ConfigureAwait(false);
                read.Token.ThrowIfCancellationRequested();
                consumed += count;
                if (consumed > maximumBytes) throw new IOException("The response exceeds the configured limit.");
                if (count == 0) { ended = true; owner.Release(cancel: false); }
                return count;
            }
            catch (Exception) when (lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested)
            {
                owner.Dispose();
                throw new OperationCanceledException(cancellationToken.IsCancellationRequested ? cancellationToken : lifetime);
            }
            catch { owner.Dispose(); throw; }
            finally { Volatile.Write(ref reading, 0); }
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) owner.Dispose(); base.Dispose(disposing); }
        public override ValueTask DisposeAsync() => owner.DisposeAsync();
    }
}
