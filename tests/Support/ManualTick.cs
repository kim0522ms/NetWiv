// One PeriodicTimer per scenario. Nothing runs until the test delivers a tick.
internal sealed class ManualTick(TimeSpan interval) : TimeProvider
{
    private Action? tick;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (dueTime != interval || period != interval || tick is not null)
            throw new InvalidOperationException("Unexpected periodic timer configuration.");
        tick = () => callback(state);
        return new Registration(this);
    }

    internal void Fire() => (tick ?? throw new InvalidOperationException("No live timer."))();

    private sealed class Registration(ManualTick owner) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => owner.tick = null;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
