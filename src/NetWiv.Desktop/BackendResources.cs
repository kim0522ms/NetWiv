namespace NetWiv.Desktop;

/// <summary>Resources registered by one endpoint call, owned by its authorization after success.</summary>
public sealed class BackendResources
{
    private readonly InvokeAuthorization owner;
    private readonly Dictionary<Guid, (InvokeAuthorization Owner, IDisposable Value)> store;
    private Dictionary<Guid, IDisposable>? pending;
    private volatile bool active = true;

    internal BackendResources(InvokeAuthorization owner)
        => (this.owner, store) = (owner, owner.Session.BackendStore);

    internal bool Active => active;

    /// <summary>Transfers ownership even when registration is rejected after completion.</summary>
    public Guid Add(IDisposable value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (store)
        {
            if (active && !owner.Session.StoppingToken.IsCancellationRequested)
            {
                var id = Guid.NewGuid();
                (pending ??= []).Add(id, value);
                return id;
            }
        }
        value.Dispose();
        throw new InvalidOperationException("Backend resource registration is closed.");
    }

    /// <summary>Close only resources belonging to the calling authorization.</summary>
    public void Close(Guid id)
    {
        IDisposable? value;
        lock (store)
        {
            if (!active) throw new InvalidOperationException("The backend invocation has ended.");
            if (pending is null || !pending.Remove(id, out value))
            {
                if (!store.TryGetValue(id, out var item) || item.Owner != owner)
                    throw new UnauthorizedAccessException("Backend resource access denied.");
                store.Remove(id);
                value = item.Value;
            }
        }
        value.Dispose();
    }

    internal void Complete(Exception? failure)
    {
        Dictionary<Guid, IDisposable> registrations;
        lock (store)
        {
            active = false;
            if (pending is null) return;
            registrations = pending;
            pending = null;
            if (failure is null && !owner.Session.StoppingToken.IsCancellationRequested)
            {
                foreach (var (id, value) in registrations) store.Add(id, (owner, value));
                return;
            }
        }
        DisposeAll(registrations.Values, failure);
    }

    internal static void DisposeAll(IEnumerable<IDisposable> values, Exception? failure = null)
    {
        List<Exception>? errors = null;
        foreach (var value in values)
        {
            try { value.Dispose(); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is null) return;
        if (failure is not null) errors.Insert(0, failure);
        throw new AggregateException(errors);
    }
}

public sealed partial class DesktopSession
{
    internal Dictionary<Guid, (InvokeAuthorization Owner, IDisposable Value)> BackendStore { get; } = [];

    private void CloseBackendResources()
    {
        IDisposable[] values;
        lock (BackendStore)
        {
            values = BackendStore.Values.Select(item => item.Value).ToArray();
            BackendStore.Clear();
        }
        try { BackendResources.DisposeAll(values); }
        catch (AggregateException error) { RecordFailure(error); }
    }
}
