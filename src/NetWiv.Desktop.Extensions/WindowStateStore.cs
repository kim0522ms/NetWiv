namespace NetWiv.Desktop.Extensions;

[Flags]
public enum WindowStateFields { None = 0, Size = 1, Position = 2, State = 4, Visibility = 8, Decorations = 16, All = 31 }
public sealed record WindowPlacement(LogicalSize NormalClientSize, PhysicalPoint? NormalPosition, double ScaleFactor,
    WindowState State, bool Visible, bool Decorated);
public sealed record WindowRestoreResult(bool Found, WindowStateFields Applied, WindowStateFields Unavailable);

/// <summary>Explicit window-state persistence. Use one store owner per scoped file; retain and dispose each tracker.</summary>
public sealed class WindowStateStore : IAsyncDisposable
{
    private readonly JsonStore<Dictionary<string, WindowPlacement>> store;
    public WindowStateStore(ScopedFileSystem files, string path = "window-state.json") =>
        store = new(files, path, UtilityJsonContext.Default.DictionaryStringWindowPlacement, () => new(StringComparer.Ordinal));

    public async Task SaveAsync(string id, WindowPlacement placement, CancellationToken cancellation = default)
    {
        ValidateId(id);
        Validate(placement);
        await store.UpdateAsync(states =>
        {
            if (states.Count > 128) throw new InvalidDataException("The window-state store exceeds its entry limit.");
            if (!states.ContainsKey(id) && states.Count >= 128) throw new InvalidDataException("The window-state store is full.");
            states[id] = placement;
            return states;
        }, cancellation).ConfigureAwait(false);
    }

    public async Task<WindowPlacement?> LoadAsync(string id, CancellationToken cancellation = default)
    {
        ValidateId(id);
        var states = await store.LoadAsync(cancellation).ConfigureAwait(false);
        if (states.Count > 128) throw new InvalidDataException("The window-state store exceeds its entry limit.");
        if (!states.TryGetValue(id, out var placement)) return null;
        Validate(placement);
        return placement;
    }

    public async Task<WindowRestoreResult> RestoreAsync(DesktopWindow window, IReadOnlyList<DesktopMonitor> monitors,
        WindowStateFields fields = WindowStateFields.Size | WindowStateFields.Position | WindowStateFields.State,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(monitors);
        if ((fields & ~WindowStateFields.All) != 0) throw new ArgumentOutOfRangeException(nameof(fields));
        var placement = await LoadAsync(window.Id, cancellation).ConfigureAwait(false);
        if (placement is null) return new(false, WindowStateFields.None, WindowStateFields.None);
        var capabilities = await window.GetCapabilitiesAsync(cancellation).ConfigureAwait(false);
        var applied = WindowStateFields.None;
        // Native decorations affect the client area, so restore them before its size.
        if ((fields & WindowStateFields.Decorations) != 0 && (capabilities & WindowCapabilities.Decorations) != 0)
        {
            await window.SetDecorationsAsync(placement.Decorated, cancellation).ConfigureAwait(false);
            applied |= WindowStateFields.Decorations;
        }
        if ((fields & WindowStateFields.Size) != 0)
        {
            await window.SetStateAsync(WindowState.Normal, cancellation).ConfigureAwait(false);
            await window.SetSizeAsync(placement.NormalClientSize, cancellation).ConfigureAwait(false);
            applied |= WindowStateFields.Size;
        }
        if ((fields & WindowStateFields.Position) != 0 && (capabilities & WindowCapabilities.Position) != 0 &&
            placement.NormalPosition is { } position && IntersectsMonitor(placement, monitors))
        {
            await window.SetPositionAsync(position, cancellation).ConfigureAwait(false);
            applied |= WindowStateFields.Position;
        }
        if ((fields & WindowStateFields.State) != 0)
        {
            var state = placement.State == WindowState.Minimized ? WindowState.Normal : placement.State;
            var required = state == WindowState.Maximized ? WindowCapabilities.Maximize : state == WindowState.Fullscreen ? WindowCapabilities.Fullscreen : WindowCapabilities.None;
            if ((capabilities & required) == required)
            {
                await window.SetStateAsync(state, cancellation).ConfigureAwait(false);
                applied |= WindowStateFields.State;
            }
        }
        if ((fields & WindowStateFields.Visibility) != 0 && (capabilities & WindowCapabilities.Visibility) != 0)
        {
            await window.SetVisibleAsync(placement.Visible, cancellation).ConfigureAwait(false);
            applied |= WindowStateFields.Visibility;
        }
        return new(true, applied, fields & ~applied);
    }

    public async Task<WindowStateTracker> TrackAsync(DesktopWindow window, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        var prior = await LoadAsync(window.Id, cancellation).ConfigureAwait(false);
        return await WindowStateTracker.CreateAsync(this, window, prior, cancellation).ConfigureAwait(false);
    }

    private static bool IntersectsMonitor(WindowPlacement placement, IReadOnlyList<DesktopMonitor> monitors)
    {
        var position = placement.NormalPosition!.Value;
        var size = DpiCoordinates.ToPhysical(placement.NormalClientSize, placement.ScaleFactor);
        return monitors.Any(m => m.WorkAreaSize.Width > 0 && m.WorkAreaSize.Height > 0 &&
            position.X < (long)m.WorkAreaPosition.X + m.WorkAreaSize.Width && (long)position.X + size.Width > m.WorkAreaPosition.X &&
            position.Y < (long)m.WorkAreaPosition.Y + m.WorkAreaSize.Height && (long)position.Y + size.Height > m.WorkAreaPosition.Y);
    }

    private static void ValidateId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Length > 256) throw new ArgumentOutOfRangeException(nameof(id));
    }
    private static void Validate(WindowPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        if (!Enum.IsDefined(placement.State) || !double.IsFinite(placement.NormalClientSize.Width) ||
            !double.IsFinite(placement.NormalClientSize.Height) || placement.NormalClientSize.Width <= 0 || placement.NormalClientSize.Height <= 0)
            throw new InvalidDataException("Invalid persisted window geometry.");
        _ = DpiCoordinates.ToPhysical(placement.NormalClientSize, placement.ScaleFactor);
    }
    public ValueTask DisposeAsync() => store.DisposeAsync();
}

/// <summary>Tracks native snapshots in memory. Save/dispose explicitly before disposing its store.</summary>
public sealed class WindowStateTracker : IAsyncDisposable
{
    private readonly WindowStateStore store;
    private readonly DesktopWindow window;
    private readonly object gate = new();
    private readonly SemaphoreSlim operations = new(1);
    private IDisposable? subscription;
    private WindowPlacement? placement;
    private bool observed;
    private bool disposed;
    private WindowStateTracker(WindowStateStore store, DesktopWindow window, WindowPlacement? prior) =>
        (this.store, this.window, placement) = (store, window, prior);

    internal static async Task<WindowStateTracker> CreateAsync(WindowStateStore store, DesktopWindow window, WindowPlacement? prior, CancellationToken cancellation)
    {
        var tracker = new WindowStateTracker(store, window, prior);
        tracker.subscription = window.Subscribe(change => tracker.Capture(change.Snapshot));
        try
        {
            var snapshot = await window.GetSnapshotAsync(cancellation).ConfigureAwait(false);
            lock (tracker.gate) if (!tracker.observed)
            {
                if (window.LastNormalSnapshot is { } normal) tracker.Capture(normal);
                if (tracker.placement is null && snapshot.State != WindowState.Normal)
                    throw new InvalidOperationException("Begin tracking in normal state or supply previously persisted normal geometry.");
                tracker.Capture(snapshot);
            }
            return tracker;
        }
        catch { tracker.subscription.Dispose(); throw; }
    }
    private void Capture(WindowSnapshot snapshot)
    {
        lock (gate)
        {
            if (disposed) return;
            if (placement is null && snapshot.State != WindowState.Normal) return;
            observed = true;
            var normal = snapshot.State == WindowState.Normal || placement is null;
            placement = new(normal ? snapshot.ClientSize : placement!.NormalClientSize,
                normal ? snapshot.Position : placement!.NormalPosition, normal ? snapshot.ScaleFactor : placement!.ScaleFactor,
                snapshot.State, snapshot.Visible, snapshot.Decorated);
        }
    }
    public async Task SaveAsync(CancellationToken cancellation = default)
    {
        await operations.WaitAsync(cancellation).ConfigureAwait(false);
        try { await SaveCoreAsync(cancellation).ConfigureAwait(false); }
        finally { operations.Release(); }
    }
    private async Task SaveCoreAsync(CancellationToken cancellation)
    {
        // Native callbacks retain these synchronously, even if close discards deferred subscribers.
        if (window.LastNormalSnapshot is { } normal) Capture(normal);
        if (window.LastSnapshot is { } latest) Capture(latest);
        WindowPlacement snapshot;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            snapshot = placement ?? throw new InvalidOperationException("No window snapshot is available.");
        }
        await store.SaveAsync(window.Id, snapshot, cancellation).ConfigureAwait(false);
    }
    public async ValueTask DisposeAsync()
    {
        await operations.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (gate) if (disposed) return;
            try { await SaveCoreAsync(CancellationToken.None).ConfigureAwait(false); }
            finally
            {
                lock (gate) disposed = true;
                subscription?.Dispose();
            }
        }
        finally
        {
            operations.Release();
        }
    }
}
