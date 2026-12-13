namespace NetWiv.Desktop;

public sealed partial class DesktopWindow
{
    // The session owns live windows. A transient must not keep its closed owner alive.
    private WeakReference<DesktopWindow>? nativeOwner;
    /// <summary>The last successfully applied native transient owner, if both windows are still live.</summary>
    public DesktopWindow? Owner => !IsClosed && Volatile.Read(ref nativeOwner) is { } reference &&
        reference.TryGetTarget(out var owner) && !owner.IsClosed ? owner : null;
    public async ValueTask<WindowInteractionCapabilities> GetInteractionCapabilitiesAsync(CancellationToken token = default)
    {
        var host = await hostReady.Task.ConfigureAwait(false);
        return await Dispatcher.InvokeAsync(() => (host as IWindowInteractionHost)?.Capabilities ?? WindowInteractionCapabilities.None, token).ConfigureAwait(false);
    }
    private ValueTask Interact(WindowInteractionCapabilities required, Func<IWindowInteractionHost, ValueTask> operation,
        CancellationToken token) => Mutate(host => host is IWindowInteractionHost features && (features.Capabilities & required) == required
            ? operation(features) : throw new NotSupportedException("The backend does not support this window interaction."), token);
    public ValueTask SetCursorAsync(CursorIcon icon, CancellationToken token = default)
    {
        if (!Enum.IsDefined(icon)) throw new ArgumentOutOfRangeException(nameof(icon));
        return Interact(WindowInteractionCapabilities.CursorIcon, host => host.SetCursorAsync(icon), token);
    }
    public ValueTask SetCursorVisibleAsync(bool visible, CancellationToken token = default) =>
        Interact(WindowInteractionCapabilities.CursorVisibility, host => host.SetCursorVisibleAsync(visible), token);
    public ValueTask SetCursorPositionAsync(PhysicalPoint position, CancellationToken token = default) =>
        Interact(WindowInteractionCapabilities.CursorPosition, host => host.SetCursorPositionAsync(position), token);
    public ValueTask SetCursorGrabAsync(CursorGrabMode mode, CancellationToken token = default)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        return Interact(WindowInteractionCapabilities.CursorGrab, host => host.SetCursorGrabAsync(mode), token);
    }
    public ValueTask SetHitTestVisibleAsync(bool visible, CancellationToken token = default) =>
        Interact(WindowInteractionCapabilities.HitTest, host => host.SetHitTestVisibleAsync(visible), token);
    public ValueTask BeginMoveDragAsync(CancellationToken token = default) =>
        Interact(WindowInteractionCapabilities.MoveDrag, host => host.BeginMoveDragAsync(), token);
    public ValueTask BeginResizeDragAsync(ResizeEdge edge, CancellationToken token = default)
    {
        if (!Enum.IsDefined(edge)) throw new ArgumentOutOfRangeException(nameof(edge));
        return Interact(WindowInteractionCapabilities.ResizeDrag, host => host.BeginResizeDragAsync(edge), token);
    }
    public ValueTask SetAttentionAsync(UserAttentionKind kind, bool requested, CancellationToken token = default)
    {
        if (!Enum.IsDefined(kind)) throw new ArgumentOutOfRangeException(nameof(kind));
        return Interact(WindowInteractionCapabilities.Attention, host => host.SetAttentionAsync(kind, requested), token);
    }
    public ValueTask SetTaskbarProgressAsync(TaskbarProgress progress, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        if (!Enum.IsDefined(progress.State) || !double.IsFinite(progress.Value) || progress.Value is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(progress));
        return Interact(WindowInteractionCapabilities.TaskbarProgress, host => host.SetTaskbarProgressAsync(progress), token);
    }
    public ValueTask SetBadgeAsync(string? text, CancellationToken token = default)
    {
        if (text?.Contains('\0', StringComparison.Ordinal) == true) throw new ArgumentException("Badge text cannot contain a null.", nameof(text));
        return Interact(WindowInteractionCapabilities.Badge, host => host.SetBadgeAsync(text), token);
    }
    public ValueTask SetVisibleOnAllWorkspacesAsync(bool visible, CancellationToken token = default) =>
        Interact(WindowInteractionCapabilities.Workspaces, host => host.SetVisibleOnAllWorkspacesAsync(visible), token);
    public ValueTask SetTitleBarStyleAsync(WindowTitleBarStyle style, CancellationToken token = default)
    {
        if (!Enum.IsDefined(style)) throw new ArgumentOutOfRangeException(nameof(style));
        return Interact(WindowInteractionCapabilities.TitleBar, host => host.SetTitleBarStyleAsync(style), token);
    }
    public async ValueTask SetOwnerAsync(DesktopWindow? owner, CancellationToken beforeAdmission = default)
    {
        if (owner is not null && !ReferenceEquals(owner.Session, session)) throw new ArgumentException("An owner must belong to the same session.", nameof(owner));
        await session.WindowOwnership.WaitAsync(beforeAdmission).ConfigureAwait(false);
        try
        {
            for (var ancestor = owner; ancestor is not null; ancestor = ancestor.Owner)
                if (ReferenceEquals(ancestor, this)) throw new ArgumentException("A native owner relationship cannot form a cycle.", nameof(owner));
            if (owner?.IsClosed == true) throw new ObjectDisposedException(nameof(owner));
            var ownerHost = owner is null ? null : await owner.HostReady.ConfigureAwait(false);
            await Interact(WindowInteractionCapabilities.Owner, host => host.SetOwnerAsync(ownerHost), beforeAdmission).ConfigureAwait(false);
            await Dispatcher.InvokeSystemAsync(() =>
            {
                Volatile.Write(ref nativeOwner, owner is null ? null : new WeakReference<DesktopWindow>(owner));
                return true;
            }).ConfigureAwait(false);
        }
        finally { session.WindowOwnership.Release(); }
    }
}

public sealed partial class DesktopSession
{
    internal SemaphoreSlim WindowOwnership { get; } = new(1, 1);
}
