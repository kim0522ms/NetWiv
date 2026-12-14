namespace NetWiv.Desktop;

/// <summary>A bounded queue drained by the native event loop on its owning thread.
/// Cancellation is checked before admission; accepted work returns its actual result.</summary>
public sealed class QueuedUiDispatcher : IUiDispatcher, INativeMessageFilterSource
{
    internal Action? RequestApplicationStop { get; init; }
    internal HashSet<INativeWindowHandle>? TopLevels { get; init; }
    internal Action<INativeWindowHandle>? TopLevelAdded { get; set; }
    private readonly object gate = new();
    private readonly Queue<Work> queue = new();
    private readonly Action wake;
    private readonly int capacity;
    private readonly int drainBudget;
    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private bool pendingWake;
    private Exception? stopped;
    private Exception? admissionClosed;
    private bool draining;

    public QueuedUiDispatcher(Action wake, int capacity = 1024, int drainBudget = 64,
        INativeMessageFilterRegistry? nativeMessageFilters = null)
    {
        ArgumentNullException.ThrowIfNull(wake);
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (drainBudget <= 0) throw new ArgumentOutOfRangeException(nameof(drainBudget));
        this.wake = wake;
        this.capacity = capacity;
        this.drainBudget = drainBudget;
        NativeMessageFilters = nativeMessageFilters;
    }

    public event Action<Exception>? Faulted;
    public INativeMessageFilterRegistry? NativeMessageFilters { get; }
    public bool IsAdmissionOpen { get { lock (gate) return admissionClosed is null && stopped is null; } }
    public bool CheckAccess() => Environment.CurrentManagedThreadId == ownerThread;

    // A native continuation can stay in this dispatcher turn only when it cannot
    // overtake queued work (notably a child reparent) or bypass lease validation.
    internal bool CanContinueOnUiThread()
    {
        if (!CheckAccess() || !draining || UiExecutionContext.Current is not null) return false;
        lock (gate) return queue.Count == 0 && admissionClosed is null && stopped is null;
    }

    public void Post(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        Enqueue(new Work(() =>
        {
            try { work(); }
            catch (Exception error) { Fail(error); }
        }, _ => { }, UiExecutionContext.Current, UiExecutionContext.IsSystem));
    }

    public ValueTask<T> InvokeAsync<T>(Func<T> work, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        beforeAdmission.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new Work(() =>
        {
            try { completion.TrySetResult(work()); }
            catch (Exception error) { completion.TrySetException(error); }
        }, error => completion.TrySetException(error), UiExecutionContext.Current, UiExecutionContext.IsSystem));
        return new ValueTask<T>(completion.Task);
    }

    private void Enqueue(Work work)
    {
        bool signal;
        lock (gate)
        {
            if (stopped is not null) throw new InvalidOperationException("The UI dispatcher has stopped.", stopped);
            if (!work.System && admissionClosed is not null) throw new InvalidOperationException("UI work admission has closed.", admissionClosed);
            if (queue.Count >= capacity) throw new InvalidOperationException("The UI queue is full.");
            queue.Enqueue(work);
            signal = !pendingWake;
            pendingWake = true;
        }
        if (signal) Signal();
    }

    private void Signal()
    {
        try { wake(); }
        catch (Exception error)
        {
            Stop(error);
            NotifyFault(error);
        }
    }

    /// <summary>Processes one bounded turn. Never call this from a native callback recursively.</summary>
    public void Drain()
    {
        if (!CheckAccess()) throw new InvalidOperationException("Only the owning UI thread can drain work.");
        if (draining) return;
        draining = true;
        try
        {
            for (var count = 0; count < drainBudget; count++)
            {
                Work work;
                lock (gate) { if (!queue.TryDequeue(out work)) break; }
                try
                {
                    using var scope = UiExecutionContext.Enter(work.Lease, work.System);
                    work.Lease?.Validate();
                    work.Execute();
                }
                catch (Exception error) { work.Reject(error); }
            }
        }
        finally
        {
            draining = false;
            bool signal;
            lock (gate)
            {
                pendingWake = false;
                signal = stopped is null && queue.Count != 0;
                if (signal) pendingWake = true;
            }
            if (signal) Signal();
        }
    }

    public void Stop(Exception? reason = null)
    {
        Work[] rejected;
        Exception error;
        lock (gate)
        {
            if (stopped is not null) return;
            error = stopped = reason ?? new InvalidOperationException("The UI dispatcher has stopped.");
            admissionClosed = error;
            rejected = queue.ToArray();
            queue.Clear();
            pendingWake = false;
        }
        foreach (var work in rejected) work.Reject(error);
    }

    /// <summary>Closes ordinary work while preserving the bounded cleanup queue and native wake source.</summary>
    public void CloseAdmission(Exception? reason = null)
    {
        Work[] rejected;
        Exception error;
        lock (gate)
        {
            if (admissionClosed is not null) return;
            error = admissionClosed = reason ?? new InvalidOperationException("UI work admission has closed.");
            rejected = queue.Where(work => !work.System).ToArray();
            var retained = queue.Where(work => work.System).ToArray();
            queue.Clear();
            foreach (var work in retained) queue.Enqueue(work);
        }
        foreach (var work in rejected) work.Reject(error);
    }

    private void Fail(Exception error)
    {
        CloseAdmission(error);
        NotifyFault(error);
    }
    private void NotifyFault(Exception error)
    {
        try { Faulted?.Invoke(error); }
        catch { /* Never propagate an exception across an OS wake/callback boundary. */ }
    }

    private readonly record struct Work(Action Execute, Action<Exception> Reject, UiExecutionLease? Lease, bool System);
}
