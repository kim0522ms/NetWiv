namespace NetWiv.Desktop.MacOS;

/// <summary>The task owns a separate reference to its NSInputStream. A stopped task
/// must not free that reference while a native worker is still reading.</summary>
internal sealed class MacRequestStream(nint handle) : Stream
{
    private readonly object gate = new();
    private nint body = handle != 0 ? handle : throw new IOException("WKWebView did not supply a request stream.");
    private bool reading;
    private bool closed;

    public override bool CanRead => !closed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override unsafe int Read(Span<byte> buffer)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (reading) throw new InvalidOperationException("Concurrent request reads are not supported.");
            if (buffer.IsEmpty) return 0;
            reading = true;
        }
        try
        {
            fixed (byte* destination = buffer)
            {
                var count = AppleNative.BodyRead(body, destination, (nuint)Math.Min(buffer.Length, 64 * 1024));
                return count >= 0 ? checked((int)count) : throw new IOException("WKWebView request body read failed.");
            }
        }
        finally
        {
            lock (gate)
            {
                reading = false;
                if (closed) CloseBody();
            }
        }
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        new(Task.Run(() => Read(buffer.Span), cancellationToken));

    protected override void Dispose(bool disposing)
    {
        lock (gate)
        {
            closed = true;
            if (!reading) CloseBody();
        }
        base.Dispose(disposing);
    }

    private void CloseBody()
    {
        if (body == 0) return;
        AppleNative.BodyClose(body);
        body = 0;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
