namespace NetWiv.Desktop.MacOS;

/// <summary>One terminal owner for AppKit's asynchronous window-state transition.</summary>
internal sealed class MacWindowStateTransition
{
    private TaskCompletionSource? completion;
    internal WindowState Desired { get; private set; }
    internal bool Pending => completion is not null;
    internal Task Begin(WindowState desired)
    {
        if (completion is not null) throw new InvalidOperationException("An AppKit state transition is already pending.");
        Desired = desired;
        completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return completion.Task;
    }
    internal bool Observe(WindowState actual)
    {
        if (completion is null || actual != Desired) return false;
        var pending = completion; completion = null; pending.TrySetResult(); return true;
    }
    internal void Fail(Exception error)
    {
        var pending = completion; completion = null; pending?.TrySetException(error);
    }
}
