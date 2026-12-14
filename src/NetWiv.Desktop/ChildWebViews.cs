namespace NetWiv.Desktop;

public sealed partial class DesktopWindow
{
    private readonly object childrenGate = new();
    private HashSet<DesktopWebView>? children;
    public IReadOnlyList<DesktopWebView> WebViews
    {
        get
        {
            lock (childrenGate)
            {
                if (children is not { Count: > 0 }) return new[] { WebView };
                // A child can be reserved here before reparenting commits.
                var result = new DesktopWebView[children.Count + 1];
                result[0] = WebView;
                var count = 1;
                foreach (var child in children)
                    if (ReferenceEquals(child.Parent, this)) result[count++] = child;
                return count == result.Length ? result : result[..count];
            }
        }
    }
    internal void ReserveChild(DesktopWebView view)
    {
        lock (childrenGate)
        {
            if (IsClosed) throw new ObjectDisposedException(nameof(DesktopWindow));
            (children ??= []).Add(view);
        }
    }
    internal void RemoveChild(DesktopWebView view) { lock (childrenGate) children?.Remove(view); }
    private async Task CloseChildrenAsync()
    {
        DesktopWebView[] snapshot;
        lock (childrenGate) snapshot = children?.ToArray() ?? [];
        List<Exception>? errors = null;
        foreach (var child in snapshot)
        {
            try { await child.CloseAsync().ConfigureAwait(false); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors is not null) throw new AggregateException("Child WebView cleanup failed.", errors);
    }
    private void InvalidateChildren()
    {
        DesktopWebView[] snapshot;
        lock (childrenGate) snapshot = children?.ToArray() ?? [];
        foreach (var child in snapshot) child.NativeParentClosed();
    }

    public ValueTask<DesktopWebView> CreateWebViewAsync(string id, WebViewOptions options, LogicalRect bounds,
        CancellationToken beforeAdmission = default) => CreateWebViewAsync(id, options, bounds, false, beforeAdmission);

    public async ValueTask<DesktopWebView> CreateWebViewAsync(string id, WebViewOptions options, LogicalRect bounds,
        bool initiallyFocused, CancellationToken beforeAdmission = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Contains(':', StringComparison.Ordinal)) throw new ArgumentException("Child view IDs cannot contain ':'.", nameof(id));
        ArgumentNullException.ThrowIfNull(options);
        options = FeatureValidation.SnapshotWebView(options);
        FeatureValidation.Rect(bounds);
        beforeAdmission.ThrowIfCancellationRequested();
        var child = new DesktopWebView(this, id, session.Endpoints, session.Permissions);
        session.RegisterWebView(child);
        try
        {
            ReserveChild(child);
            var host = await hostReady.Task.ConfigureAwait(false);
            var operation = await Dispatcher.InvokeAsync(() =>
            {
                if (IsClosed || session.State != DesktopSessionState.Running) throw new ObjectDisposedException(nameof(DesktopWindow));
                return host is IChildWebViewFactory factory ? factory.CreateWebViewAsync(options, bounds, child.Callbacks, initiallyFocused)
                    : throw new NotSupportedException("The backend does not support child WebViews.");
            }, beforeAdmission).ConfigureAwait(false);
            child.Attach(await operation.ConfigureAwait(false));
            if (IsClosed || child.IsClosed || session.State != DesktopSessionState.Running)
            {
                await child.CloseAsync().ConfigureAwait(false);
                throw new InvalidOperationException("The parent closed during child creation.");
            }
            child.ObserveAssets(options);
            return child;
        }
        catch (Exception error)
        {
            child.CreationFailed(error);
            RemoveChild(child);
            session.RemoveWebView(child);
            throw;
        }
    }
}

public sealed partial class DesktopSession
{
    private readonly Dictionary<string, DesktopWebView> childViews = new(StringComparer.Ordinal);
    internal EndpointRegistry Endpoints => endpoints;
    internal EndpointPermissions Permissions => permissions;
    internal void RegisterWebView(DesktopWebView view)
    {
        lock (gate)
        {
            if (state != DesktopSessionState.Running) throw new InvalidOperationException("The desktop session is not running.");
            if (!childViews.TryAdd(view.Id, view)) throw new ArgumentException("The WebView ID is already in use.");
        }
    }
    internal void RemoveWebView(DesktopWebView view)
    {
        lock (gate)
        {
            if (childViews.TryGetValue(view.Id, out var current) && ReferenceEquals(current, view)) childViews.Remove(view.Id);
        }
    }
    public DesktopWebView GetWebView(string id)
    {
        lock (gate)
        {
            if (childViews.TryGetValue(id, out var child)) return child;
            foreach (var window in windows.Values)
                if (window.WebViewId == id) return window.WebView;
            throw new KeyNotFoundException("The WebView does not exist.");
        }
    }
    public IWebViewHost GetWebViewHost(string id) => GetWebView(id).Host;
}
