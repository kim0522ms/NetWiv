namespace NetWiv.Desktop;

/// <summary>One credited chunk; buffers are revoked independently of application handler cooperation.</summary>
internal sealed class UploadBody(Func<long, ValueTask> consumed, Action release, CancellationToken lifetime) : Stream
{
    private readonly object gate = new();
    private TaskCompletionSource changed = NewSignal();
    private byte[]? buffer;
    private int offset;
    private int reading;
    private long sequence;
    private long position;
    private bool active;
    private bool ended;
    private bool revoked;
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Activate() { lock (gate) { if (revoked) return false; active = true; return true; } }

    internal bool Item(long incoming, string encoded)
    {
        if (!TryDecodeChunk(encoded, out var bytes)) return false;
        TaskCompletionSource signal;
        lock (gate)
        {
            if (!active || revoked || ended || buffer is not null || incoming != sequence || sequence == long.MaxValue) return false;
            sequence = checked(sequence + 1);
            buffer = bytes;
            offset = 0;
            signal = changed;
            changed = NewSignal();
        }
        signal.TrySetResult();
        return true;
    }

    internal static bool TryDecodeChunk(string encoded, out byte[] bytes)
    {
        bytes = [];
        if (encoded.Length is 0 or > 65536 || encoded.Length % 4 != 0) return false;
        var padding = encoded[^1] == '=' ? encoded[^2] == '=' ? 2 : 1 : 0;
        var characters = encoded.Length - padding;
        for (var index = 0; index < characters; index++)
            if (Base64Value(encoded[index]) < 0) return false;
        // Reject noncanonical unused bits without allocating a second base64 string.
        var last = Base64Value(encoded[characters - 1]);
        if (padding == 2 && (last & 15) != 0 || padding == 1 && (last & 3) != 0) return false;
        bytes = new byte[encoded.Length / 4 * 3 - padding];
        return Convert.TryFromBase64String(encoded, bytes, out var written) && written == bytes.Length;
    }

    private static int Base64Value(char value) => value switch
    {
        >= 'A' and <= 'Z' => value - 'A',
        >= 'a' and <= 'z' => value - 'a' + 26,
        >= '0' and <= '9' => value - '0' + 52,
        '+' => 62,
        '/' => 63,
        _ => -1
    };

    internal bool End(long incoming)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (!active || revoked || ended || buffer is not null || incoming != sequence) return false;
            ended = true;
            signal = changed;
        }
        signal.TrySetResult();
        return true;
    }

    internal void Revoke()
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (revoked) return;
            revoked = true;
            buffer = null;
            signal = changed;
        }
        release();
        signal.TrySetResult();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref reading, 1, 0) != 0) throw new InvalidOperationException("An upload supports one reader.");
        try
        {
            using var cancellation = lifetime.CanBeCanceled && cancellationToken.CanBeCanceled && lifetime != cancellationToken
                ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellationToken) : null;
            var token = cancellation?.Token ?? (cancellationToken.CanBeCanceled ? cancellationToken : lifetime);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task? wait = null;
                long acknowledgement = -1;
                var count = 0;
                lock (gate)
                {
                    if (revoked) throw new OperationCanceledException(lifetime);
                    if (destination.Length == 0) return 0;
                    if (buffer is not null)
                    {
                        count = Math.Min(destination.Length, buffer.Length - offset);
                        buffer.AsMemory(offset, count).CopyTo(destination);
                        offset += count;
                        position = checked(position + count);
                        if (offset == buffer.Length) { buffer = null; acknowledgement = sequence - 1; }
                    }
                    else if (ended) return 0;
                    else wait = changed.Task;
                }
                if (wait is not null) { await wait.WaitAsync(token).ConfigureAwait(false); continue; }
                if (acknowledgement >= 0) await consumed(acknowledgement).ConfigureAwait(false);
                return count;
            }
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    protected override void Dispose(bool disposing) { if (disposing) Revoke(); base.Dispose(disposing); }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get { lock (gate) return position; } set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use asynchronous upload reads.");
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
