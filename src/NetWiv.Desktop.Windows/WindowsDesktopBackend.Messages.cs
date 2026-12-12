using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

public sealed partial class WindowsDesktopBackend : INativeMessageFilterRegistry
{
    private readonly List<MessageFilterSubscription> _messageFilters = [];

    public IDisposable Register(Func<nint, uint, nuint, nint, bool> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (!Dispatcher.CheckAccess()) throw new InvalidOperationException("Register native message filters on the UI thread.");
        if (_stopping) throw new ObjectDisposedException(nameof(WindowsDesktopBackend));
        var subscription = new MessageFilterSubscription(this, filter);
        _messageFilters.Add(subscription);
        return subscription;
    }

    private bool FilterMessage(Message message)
    {
        using var execution = UiExecutionContext.Suppress();
        try
        {
            if (MessageFilter?.Invoke(message.HWnd, message.Value, message.WParam, message.LParam) == true) return true;
            foreach (MessageFilterSubscription subscription in _messageFilters.ToArray())
                if (subscription.Active && subscription.Filter(message.HWnd, message.Value, message.WParam, message.LParam)) return true;
        }
        catch (Exception error) { Fail(error); }
        return false;
    }

    private sealed class MessageFilterSubscription(WindowsDesktopBackend backend, Func<nint, uint, nuint, nint, bool> filter) : IDisposable
    {
        internal bool Active = true;
        internal Func<nint, uint, nuint, nint, bool> Filter { get; } = filter;
        public void Dispose()
        {
            if (!backend.Dispatcher.CheckAccess()) throw new InvalidOperationException("Dispose native message filters on the UI thread.");
            if (!Active) return;
            Active = false;
            backend._messageFilters.Remove(this);
        }
    }
}
