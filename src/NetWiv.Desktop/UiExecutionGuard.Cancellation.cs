namespace NetWiv.Desktop;

public sealed partial class UiExecutionGuard
{
    /// <summary>Notifies once when any captured document or ownership lifetime is cancelled.
    /// The callback flows the registering execution context and may run before this method returns.
    /// Dispose the registration when the operation ends. Predicate changes do not notify;
    /// Validate remains required before completing the operation.</summary>
    public IDisposable RegisterCancellation(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (lease is null) return NoCancellationRegistration.Instance;
        var observer = new CancellationObserver(callback);
        try
        {
            var tokens = new HashSet<CancellationToken>();
            for (var current = lease; current is not null; current = current.Parent)
            {
                var token = current.Lifetime;
                if (token.CanBeCanceled && tokens.Add(token)) observer.Register(token);
            }
            return observer;
        }
        catch { observer.Dispose(); throw; }
    }

    private sealed class CancellationObserver(Action callback) : IDisposable
    {
        private List<CancellationTokenRegistration>? registrations = [];
        private Action? callbackAction = callback;
        private int notified;

        internal void Register(CancellationToken token)
        {
            // Normal Register deliberately captures the registering context. A native or
            // cleanup canceler must not lend its authority to the public callback.
            var registration = token.Register(static state => ((CancellationObserver)state!).Notify(), this);
            try { registrations!.Add(registration); }
            catch { registration.Dispose(); throw; }
        }

        private void Notify()
        {
            if (Interlocked.Exchange(ref notified, 1) == 0) Volatile.Read(ref callbackAction)?.Invoke();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref notified, 1);
            Interlocked.Exchange(ref callbackAction, null);
            var owned = Interlocked.Exchange(ref registrations, null);
            if (owned is not null) foreach (var registration in owned) registration.Dispose();
        }
    }

    private sealed class NoCancellationRegistration : IDisposable
    {
        internal static readonly NoCancellationRegistration Instance = new();
        public void Dispose() { }
    }
}
