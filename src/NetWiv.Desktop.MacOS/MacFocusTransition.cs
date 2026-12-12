namespace NetWiv.Desktop.MacOS;

/// <summary>One bounded owner for an accepted, asynchronous AppKit activation.</summary>
internal sealed class MacFocusTransition
{
    private TaskCompletionSource? completion;
    private Action? validate;
    private long deadline;
    internal Task? Current => completion?.Task;

    internal Task Begin(Action validation, long deadlineTimestamp, Action request)
    {
        validation();
        if (completion is { Task.IsCompleted: false }) return completion.Task;
        var pending = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        validate = validation;
        deadline = deadlineTimestamp;
        try { request(); validation(); }
        catch (Exception error) { Fail(error); }
        return pending.Task;
    }

    internal void Observe(bool eligible, bool focused, long now, Func<int> enterBrowser)
    {
        if (completion is not { } pending) return;
        if (pending.Task.IsCompleted) { completion = null; validate = null; return; }
        var validation = validate!;
        try
        {
            validation();
            if (now >= deadline) throw new TimeoutException("AppKit did not grant focus before the request deadline.");
            if (!eligible) throw new InvalidOperationException("The AppKit window no longer permits focus acquisition.");
            if (!focused) return;
            var entered = enterBrowser();
            validation();
            if (entered == 0) throw new InvalidOperationException("WKWebView did not accept focus in its active current parent.");
            if (!ReferenceEquals(completion, pending)) return;
            completion = null; validate = null;
            pending.TrySetResult();
        }
        catch (Exception error) { if (ReferenceEquals(completion, pending)) Fail(error); }
    }

    internal void Fail(Exception error)
    {
        var pending = completion;
        completion = null; validate = null;
        pending?.TrySetException(error);
    }

    // Cancellation may run on a worker while the UI queue is full/stopping.
    // Complete the waiter immediately; only the UI owner clears native state.
    internal void FailWaiter(Task expected, Exception error)
    {
        var pending = Volatile.Read(ref completion);
        if (ReferenceEquals(pending?.Task, expected)) pending.TrySetException(error);
    }

    internal void FailIfCurrent(Task expected, Exception error)
    {
        if (ReferenceEquals(Current, expected)) Fail(error);
    }

    internal static async Task WaitForCallerAsync(Task pending, UiExecutionGuard caller)
    {
        // A joining caller owns only its wait, never another caller's native
        // acquisition. Its revocation must not cancel that shared operation.
        using var cancelled = new CancellationTokenSource();
        using var registration = caller.RegisterCancellation(cancelled.Cancel);
        await pending.WaitAsync(TimeSpan.FromSeconds(5), cancelled.Token).ConfigureAwait(false);
        caller.Validate();
    }
}
