namespace NetWiv.Desktop;

/// <summary>One permit per bounded outstanding item. Acknowledgements are strictly sequential.</summary>
internal sealed class StreamCredit(int capacity, SemaphoreSlim documentBudget, Action? blocked = null) : IDisposable
{
    private readonly object gate = new();
    private readonly SemaphoreSlim available = new(capacity, capacity);
    private long produced;
    private long acknowledged;
    private int reserved;
    private bool revoked;
    private volatile Task? waiting;

    internal bool IsWaiting => waiting is { IsCompleted: false };

    private Task WaitForPermit(SemaphoreSlim permits, CancellationToken cancellation)
    {
        var wait = permits.WaitAsync(cancellation);
        if (!wait.IsCompleted)
        {
            waiting = wait;
            blocked?.Invoke();
        }
        return wait;
    }

    internal async ValueTask TakeAsync(CancellationToken cancellation)
    {
        await WaitForPermit(available, cancellation).ConfigureAwait(false);
        try { await WaitForPermit(documentBudget, cancellation).ConfigureAwait(false); }
        catch
        {
            // Cancelling the second wait must not consume the stream's own permit.
            available.Release();
            throw;
        }
        waiting = null;
        lock (gate)
        {
            if (revoked) { documentBudget.Release(); throw new OperationCanceledException(); }
            reserved++;
        }
    }

    internal long Produced()
    {
        lock (gate)
        {
            if (revoked) throw new OperationCanceledException();
            return checked(produced++);
        }
    }

    internal bool Acknowledge(long sequence)
    {
        lock (gate)
        {
            if (revoked || sequence != acknowledged || sequence >= produced) return false;
            acknowledged++;
            reserved--;
            documentBudget.Release();
            available.Release();
            return true;
        }
    }

    internal long Count { get { lock (gate) return produced; } }
    internal bool IsRevoked { get { lock (gate) return revoked; } }
    internal void Revoke()
    {
        lock (gate)
        {
            if (revoked) return;
            revoked = true;
            if (reserved != 0) documentBudget.Release(reserved);
            reserved = 0;
        }
    }
    public void Dispose()
    {
        Revoke();
        available.Dispose();
    }
}
