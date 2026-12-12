namespace NetWiv.Desktop.Extensions;

/// <summary>Plugins are supplied as concrete instances by trusted host code; no assembly scanning is performed.</summary>
public interface IDesktopPlugin
{
    string Id { get; }
    void Register(DesktopPluginRegistration registration);
    ValueTask StartAsync(DesktopPluginContext context, CancellationToken cancellation);
    ValueTask StopAsync(CancellationToken cancellation);
}

public sealed record DesktopPluginContext(DesktopSession Session, DesktopServiceProvider Services);
public sealed record DesktopPluginRegistration(EndpointRegistry Endpoints, DesktopServiceRegistry Services);

/// <summary>Explicit singleton factories with disposal ownership. Services cannot be added after the host is installed.</summary>
public sealed class DesktopServiceRegistry
{
    private readonly Dictionary<Type, Func<DesktopServiceProvider, object>> factories = [];
    private bool frozen;
    public void AddSingleton<T>(Func<DesktopServiceProvider, T> factory) where T : class
    {
        if (frozen) throw new InvalidOperationException("Service registration is closed.");
        ArgumentNullException.ThrowIfNull(factory);
        if (!factories.TryAdd(typeof(T), provider => factory(provider)))
            throw new ArgumentException("The service is already registered.", nameof(factory));
    }
    internal DesktopServiceProvider Build()
    {
        if (frozen) throw new InvalidOperationException("Services have already been built.");
        frozen = true;
        return new(new(factories));
    }
}

public sealed class DesktopServiceProvider : IAsyncDisposable
{
    private readonly Dictionary<Type, Func<DesktopServiceProvider, object>> factories;
    private readonly Dictionary<Type, object> instances = [];
    private readonly List<object> owned = [];
    private readonly HashSet<Type> creating = [];
    private readonly object gate = new();
    private bool disposed;
    private Task? disposal;
    internal DesktopServiceProvider(Dictionary<Type, Func<DesktopServiceProvider, object>> factories) => this.factories = factories;
    public T GetRequired<T>() where T : class
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (instances.TryGetValue(typeof(T), out var value)) return (T)value;
            if (!factories.TryGetValue(typeof(T), out var factory)) throw new InvalidOperationException("The service is not registered.");
            if (!creating.Add(typeof(T))) throw new InvalidOperationException("A service dependency cycle was detected.");
            try
            {
                value = factory(this) ?? throw new InvalidOperationException("A service factory returned null.");
                instances.Add(typeof(T), value);
                if (!owned.Any(item => ReferenceEquals(item, value))) owned.Add(value);
                return (T)value;
            }
            finally { creating.Remove(typeof(T)); }
        }
    }
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is not null) return new(disposal);
            disposed = true;
            var snapshot = owned.ToArray();
            instances.Clear();
            owned.Clear();
            return new(disposal = DisposeCoreAsync(snapshot));
        }
    }
    private static async Task DisposeCoreAsync(object[] snapshot)
    {
        // Do not invoke user cleanup while DisposeAsync still holds the registry lock.
        await Task.Yield();
        List<Exception>? failures = null;
        foreach (var service in snapshot.Reverse())
        {
            try
            {
                if (service is IAsyncDisposable asynchronous) await asynchronous.DisposeAsync().ConfigureAwait(false);
                else if (service is IDisposable synchronous) synchronous.Dispose();
            }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is not null) throw new AggregateException("Service disposal failed.", failures);
    }
}

public sealed class DesktopPluginRegistry
{
    private readonly List<IDesktopPlugin> plugins = [];
    private bool installed;
    public void Add(IDesktopPlugin plugin)
    {
        if (installed) throw new InvalidOperationException("Plugin registration is closed.");
        ArgumentNullException.ThrowIfNull(plugin);
        ArgumentException.ThrowIfNullOrWhiteSpace(plugin.Id);
        if (plugins.Any(current => current.Id == plugin.Id)) throw new ArgumentException("The plugin ID is already registered.", nameof(plugin));
        plugins.Add(plugin);
    }

    public DesktopPluginHost Install(DesktopApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (installed) throw new InvalidOperationException("Plugins have already been installed.");
        installed = true;
        var services = new DesktopServiceRegistry();
        var registration = new DesktopPluginRegistration(builder.Endpoints.ForDocumentsOnly(), services);
        foreach (var plugin in plugins) plugin.Register(registration);
        var host = new DesktopPluginHost(plugins.ToArray(), services.Build());
        builder.Lifecycles.Add(host);
        return host;
    }
}

public sealed class DesktopPluginHost : IDesktopLifecycle, IAsyncDisposable
{
    private readonly IDesktopPlugin[] plugins;
    private readonly SemaphoreSlim gate = new(1);
    private int started;
    private bool attempted;
    private bool stopped;
    internal DesktopPluginHost(IDesktopPlugin[] plugins, DesktopServiceProvider services) => (this.plugins, Services) = (plugins, services);
    public DesktopServiceProvider Services { get; }

    public async ValueTask StartAsync(DesktopSession session, CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (attempted || stopped) throw new InvalidOperationException("A plugin host starts once.");
            attempted = true;
            try
            {
                foreach (var plugin in plugins)
                {
                    cancellation.ThrowIfCancellationRequested();
                    // Include a failing plugin in rollback: it may already own partial resources.
                    started++;
                    await plugin.StartAsync(new(session, Services), cancellation).ConfigureAwait(false);
                }
            }
            catch (Exception original)
            {
                try { await StopCoreAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public ValueTask StopAsync(DesktopSession session, CancellationToken cancellation) => StopAsync(cancellation);
    private async ValueTask StopAsync(CancellationToken cancellation)
    {
        // Stop always drains every owner, even when the shutdown token has expired.
        await gate.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync(cancellation).ConfigureAwait(false); }
        finally { gate.Release(); }
    }
    private async ValueTask StopCoreAsync(CancellationToken cancellation)
    {
        if (stopped) return;
        stopped = true;
        List<Exception>? failures = null;
        while (started > 0)
        {
            try { await plugins[--started].StopAsync(cancellation).ConfigureAwait(false); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        try { await Services.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { (failures ??= []).Add(error); }
        if (failures is not null) throw new AggregateException("Plugin shutdown failed.", failures);
    }
    public ValueTask DisposeAsync() => StopAsync(CancellationToken.None);
}
