using NetWiv.Desktop;
using System.Runtime.CompilerServices;

// Only dispatcher wakes and explicit completion signals advance the pump. The watchdog
// diagnoses a missing signal; it never determines whether the asserted operation succeeded.
internal sealed class UiTestPump
{
    private readonly object gate = new();
    private long revision;
    internal long DispatcherWakes { get { lock (gate) return dispatcherWakes; } }
    private long dispatcherWakes;
    internal QueuedUiDispatcher Dispatcher { get; }

    internal UiTestPump(int capacity = 1024, int drainBudget = 64)
        => Dispatcher = new(() => Notify(true), capacity, drainBudget);

    internal void Signal() => Notify(false);

    private void Notify(bool dispatcher)
    {
        lock (gate)
        {
            if (dispatcher) dispatcherWakes++;
            revision++;
            Monitor.PulseAll(gate);
        }
    }

    private long Revision { get { lock (gate) return revision; } }

    internal void WaitForDispatcherWake(long previous, string operation)
    {
        lock (gate)
            while (previous == dispatcherWakes)
                WaitForSignal(revision, operation);
    }

    private void WaitForSignal(long previous, string operation)
    {
        lock (gate)
            if (previous == revision && !Monitor.Wait(gate, TimeSpan.FromSeconds(30)))
                throw new TimeoutException($"Missing signal for {operation}.");
    }

    internal void Until(Task completion, [CallerArgumentExpression(nameof(completion))] string? name = null)
    {
        if (completion.IsCompleted) return;
        _ = completion.ContinueWith(static (_, state) => ((UiTestPump)state!).Signal(), this,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        Until(() => completion.IsCompleted, name);
    }

    internal void Until(Func<bool> condition, [CallerArgumentExpression(nameof(condition))] string? name = null)
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            var before = Revision;
            Dispatcher.Drain();
            if (condition()) return;
            if (watchdog.IsCancellationRequested) throw new TimeoutException($"No completion for {name}.");
            WaitForSignal(before, name ?? "dispatcher work");
        }
    }
}
