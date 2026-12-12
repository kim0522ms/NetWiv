using NetWiv.Desktop;

namespace NetWiv.Desktop.Integration;

/// <summary>Owns a primary instance and delivers validated launches after application startup.</summary>
public sealed class SingleInstanceActivation : IDesktopLifecycle, IAsyncDisposable
{
    private readonly SingleInstanceSession _instance;
    private readonly AppIntegrationDeclaration _declaration;
    private readonly LaunchActivation? _initial;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private Task? _consumer;
    private Task? _disposal;

    public SingleInstanceActivation(SingleInstanceSession instance, AppIntegrationDeclaration declaration,
        LaunchActivation? initialActivation = null)
    {
        UiExecutionContext.RequireHostContext();
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(declaration);
        _instance = instance;
        _declaration = declaration;
        // Reuse transport validation and snapshot caller-owned argument collections.
        _initial = initialActivation is null ? null : SingleInstanceSession.Decode(SingleInstanceSession.Encode(initialActivation)[4..]);
    }

    /// <summary>A declared-target validation failure, delivered on the UI thread. The whole launch is rejected.</summary>
    public event Action<LaunchActivation, ArgumentException>? Rejected;

    public ValueTask StartAsync(DesktopSession session, CancellationToken cancellationToken)
    {
        UiExecutionContext.RequireHostContext();
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_consumer is not null) throw new InvalidOperationException("Activation delivery has already started.");
            _consumer = Consume(session);
        }
        return ValueTask.CompletedTask;
    }

    private async Task Consume(DesktopSession session)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, session.StoppingToken);
        try
        {
            await session.WaitForStartupAsync(lifetime.Token).ConfigureAwait(false);
            if (_initial is not null) await Deliver(session, _initial, lifetime.Token).ConfigureAwait(false);
            await foreach (var activation in _instance.Activations(lifetime.Token).ConfigureAwait(false))
                await Deliver(session, activation, lifetime.Token).ConfigureAwait(false);
        }
        // Startup readiness can be canceled before CancelAsync notifies the linked token.
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested ||
            session.State is DesktopSessionState.Stopping or DesktopSessionState.Stopped) { }
        catch (InvalidOperationException) when (lifetime.IsCancellationRequested) { }
        catch
        {
            session.RequestStop();
            throw;
        }
    }

    private async ValueTask Deliver(DesktopSession session, LaunchActivation activation, CancellationToken cancellationToken)
    {
        ActivationTargets targets;
        try { targets = ActivationParser.Parse(_declaration, activation.Arguments, activation.WorkingDirectory); }
        catch (ArgumentException error)
        {
            using var scope = UiExecutionContext.Suppress();
            await session.Dispatcher.InvokeAsync(() =>
            {
                if (session.State == DesktopSessionState.Running) Rejected?.Invoke(activation, error);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return;
        }
        await session.DispatchActivationAsync(targets.OrderedTargets, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask StopAsync(DesktopSession session, CancellationToken cancellationToken) => DisposeAsync();

    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_disposal ??= DisposeCore());
    }

    private async Task DisposeCore()
    {
        _stop.Cancel();
        try
        {
            await _instance.DisposeAsync().ConfigureAwait(false);
            if (_consumer is not null) await _consumer.ConfigureAwait(false);
        }
        finally { _stop.Dispose(); }
    }
}
