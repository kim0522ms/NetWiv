namespace NetWiv.Desktop.MacOS;

/// <summary>Two native copies per view; cancellation removes a waiting borrower before admission.</summary>
internal sealed class MacBinaryAdmission
{
    private readonly object gate = new();
    private readonly LinkedList<Waiter> waiting = [];
    private int available = 2;
    private bool closed;

    internal ValueTask<IDisposable> EnterAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (gate)
        {
            if (closed) throw new OperationCanceledException("The native view is closed.", cancellation);
            if (available != 0 && waiting.Count == 0)
            {
                available--;
                return ValueTask.FromResult<IDisposable>(new Lease(this));
            }
            waiter = new Waiter(cancellation);
            waiter.Node = waiting.AddLast(waiter);
        }
        return WaitAsync(waiter, cancellation);
    }
    private async ValueTask<IDisposable> WaitAsync(Waiter waiter, CancellationToken cancellation)
    {
        using var registration = cancellation.Register(() =>
        {
            lock (gate)
            {
                if (waiter.Node is null) return;
                waiting.Remove(waiter.Node); waiter.Node = null;
            }
            waiter.Completion.TrySetCanceled(cancellation);
        });
        return await waiter.Completion.Task.ConfigureAwait(false);
    }
    private void Release()
    {
        Waiter? next = null;
        lock (gate)
        {
            if (waiting.First is { } first)
            {
                next = first.Value; waiting.RemoveFirst(); next.Node = null;
            }
            else available++;
        }
        next?.Completion.TrySetResult(new Lease(this));
    }
    internal void Close()
    {
        Waiter[] pending;
        lock (gate)
        {
            closed = true; pending = waiting.ToArray(); waiting.Clear();
            foreach (var waiter in pending) waiter.Node = null;
        }
        foreach (var waiter in pending) waiter.Completion.TrySetCanceled(waiter.Cancellation);
    }
    private sealed class Waiter(CancellationToken cancellation)
    {
        internal CancellationToken Cancellation { get; } = cancellation;
        internal LinkedListNode<Waiter>? Node;
        internal TaskCompletionSource<IDisposable> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Lease(MacBinaryAdmission owner) : IDisposable
    {
        private MacBinaryAdmission? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.Release();
    }
}
