namespace NetWiv.Desktop;

public enum CursorConfinementState { Pending, Active, Released }

/// <summary>One request for pointer confinement. Dispose to withdraw a pending request or release confinement.</summary>
public interface ICursorConfinement : IAsyncDisposable
{
    CursorConfinementState State { get; }
    /// <summary>True once the compositor activates confinement, false if released before activation.</summary>
    Task<bool> Activation { get; }
    /// <summary>Completes after the native request is released, including on cancellation or window closure.</summary>
    Task Completion { get; }
}

public interface ICursorConfinementHost
{
    ICursorConfinement RequestCursorConfinement(CancellationToken lifetime);
}

public sealed partial class DesktopWindow
{
    /// <summary>Request confinement on an opted-in window. The returned request can remain pending
    /// until pointer focus and compositor policy permit activation. Cancellation also releases an active request.</summary>
    public async ValueTask<ICursorConfinement> RequestCursorConfinementAsync(CancellationToken lifetime = default)
    {
        ICursorConfinement? request = null;
        await Interact(WindowInteractionCapabilities.CursorConfinementRequest, host =>
        {
            lifetime.ThrowIfCancellationRequested();
            request = host is ICursorConfinementHost owner
                ? owner.RequestCursorConfinement(lifetime)
                : throw new NotSupportedException("This backend does not support asynchronous cursor confinement.");
            return ValueTask.CompletedTask;
        }, lifetime).ConfigureAwait(false);
        return request!;
    }
}
