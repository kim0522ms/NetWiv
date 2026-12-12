namespace NetWiv.Desktop;

/// <summary>Trusted framework callbacks suppress document authority before scheduling cleanup or native ingress.</summary>
public static class UiExecutionContext
{
    private static readonly AsyncLocal<UiExecutionLease?> current = new();
    private static readonly AsyncLocal<object?> system = new();
    private static readonly object systemMarker = new();
    internal static UiExecutionLease? Current => current.Value;
    internal static bool IsSystem => system.Value is not null;
    /// <summary>Capture before asynchronous native creation. Revalidate before each later native mutation/publication.</summary>
    public static UiExecutionGuard Capture() => new(current.Value);
    /// <summary>Reject host ingress and host service creation from an endpoint's document execution scope.</summary>
    public static void RequireHostContext()
    {
        if (current.Value is not null) throw new InvalidOperationException("This operation requires host context, not a document endpoint.");
    }
    /// <summary>Adds an operation-specific lifetime and predicate to the current document lease.
    /// Both leases are revalidated in every queued UI turn; this never grants cleanup admission.</summary>
    public static UiExecutionScope Constrain(Func<bool> current, CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(current);
        return Enter(new UiExecutionLease(current, lifetime, UiExecutionContext.current.Value));
    }
    internal static UiExecutionScope Enter(UiExecutionLease? lease, bool systemWork = false)
    {
        var prior = current.Value;
        var priorSystem = system.Value is not null;
        current.Value = lease;
        system.Value = systemWork ? systemMarker : null;
        return new UiExecutionScope(prior, priorSystem);
    }
    public static UiExecutionScope Suppress() => Enter(null);
    /// <summary>Trusted cleanup only. Remains admissible after ordinary work has been closed.</summary>
    public static UiExecutionScope System() => Enter(null, systemWork: true);
    public readonly struct UiExecutionScope : IDisposable
    {
        private readonly UiExecutionLease? previous;
        private readonly bool previousSystem;
        internal UiExecutionScope(UiExecutionLease? previous, bool previousSystem) => (this.previous, this.previousSystem) = (previous, previousSystem);
        public void Dispose() { current.Value = previous; system.Value = previousSystem ? systemMarker : null; }
    }
}

public sealed partial class UiExecutionGuard
{
    private readonly UiExecutionLease? lease;
    internal UiExecutionGuard(UiExecutionLease? lease) => this.lease = lease;
    public void Validate() => lease?.Validate();
}

internal sealed class UiExecutionLease(Func<bool> current, CancellationToken lifetime, UiExecutionLease? parent = null)
{
    internal CancellationToken Lifetime => lifetime;
    internal UiExecutionLease? Parent => parent;
    internal void Validate()
    {
        parent?.Validate();
        if (lifetime.IsCancellationRequested || !current())
            throw new OperationCanceledException("The calling document is no longer active.", lifetime);
    }
}

public static class UiDispatcherSystemExtensions
{
    /// <summary>Framework/native work only. Application document operations use the normal guarded queue.</summary>
    public static void PostSystem(this IUiDispatcher dispatcher, Action work)
    {
        using var scope = UiExecutionContext.System();
        dispatcher.Post(work);
    }
    public static ValueTask<T> InvokeSystemAsync<T>(this IUiDispatcher dispatcher, Func<T> work,
        CancellationToken beforeAdmission = default)
    {
        using var scope = UiExecutionContext.System();
        return dispatcher.InvokeAsync(work, beforeAdmission);
    }
}
