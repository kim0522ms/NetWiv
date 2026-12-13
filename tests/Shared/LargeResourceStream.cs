internal sealed class LargeResourceStream(bool hold = false) : Stream
{
    internal const int Size = 17 * 1024 * 1024 + 17;
    private int cursor;
    internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (hold)
        {
            Started.TrySetResult();
            return HoldAsync(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length > 64 * 1024) throw new InvalidOperationException("Unbounded resource read.");
        int size = Math.Min(Math.Min(Size - cursor, buffer.Length), 4093);
        for (int i = 0; i < size; i++) buffer.Span[i] = (byte)(cursor++ % 251);
        return ValueTask.FromResult(size);
    }

    private async ValueTask<int> HoldAsync(CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), token); }
        catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
        throw new TimeoutException("The active read was not cancelled.");
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !Closed.TrySetResult()) throw new InvalidOperationException("Resource stream closed twice.");
        base.Dispose(disposing);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() { }
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
