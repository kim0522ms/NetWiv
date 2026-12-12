namespace NetWiv.Desktop;

public sealed partial class DesktopWindow
{
    private readonly object subscribersGate = new();
    private readonly List<WindowSubscription> subscribers = [];
    private WindowSnapshot? lastSnapshot;
    private WindowSnapshot? lastNormalSnapshot;
    private readonly object snapshotGate = new();
    private long nativeSnapshotVersion;
    private long querySnapshotVersion;
    public WindowSnapshot? LastSnapshot => Volatile.Read(ref lastSnapshot);
    public WindowSnapshot? LastNormalSnapshot => Volatile.Read(ref lastNormalSnapshot);
    public bool IsClosed => Volatile.Read(ref closed) != 0;
    public event Action<WindowEvent>? Changed;

    public IDisposable Subscribe(Action<WindowEvent> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        var subscription = new WindowSubscription(this, listener);
        lock (subscribersGate)
        {
            if (IsClosed) throw new ObjectDisposedException(nameof(DesktopWindow));
            subscribers.Add(subscription);
        }
        return subscription;
    }

    private void QueueWindowChanged(WindowEvent change)
    {
        if (IsClosed) return;
        ObserveSnapshot(change.Snapshot);
        try
        {
            Dispatcher.PostSystem(() =>
            {
                if (IsClosed || session.State != DesktopSessionState.Running) return;
                using var scope = UiExecutionContext.Suppress();
                WindowSubscription[] snapshot;
                lock (subscribersGate) snapshot = subscribers.ToArray();
                if (!IsClosed) Changed?.Invoke(change);
                foreach (var subscription in snapshot)
                {
                    if (IsClosed) break;
                    subscription.Invoke(change);
                }
            });
        }
        catch (InvalidOperationException error) { FailIfRunning(error); }
    }

    private void ClearSubscribers()
    {
        WindowSubscription[] snapshot;
        lock (subscribersGate) { snapshot = subscribers.ToArray(); subscribers.Clear(); }
        foreach (var subscriber in snapshot) subscriber.Detach();
        Changed = null;
    }

    public async ValueTask<WindowCapabilities> GetCapabilitiesAsync(CancellationToken beforeAdmission = default)
    {
        var host = await hostReady.Task.ConfigureAwait(false);
        return await Dispatcher.InvokeAsync(() => (host as IWindowFeaturesHost)?.Capabilities ?? WindowCapabilities.None,
            beforeAdmission).ConfigureAwait(false);
    }

    public async ValueTask<WindowSnapshot> GetSnapshotAsync(CancellationToken beforeAdmission = default)
    {
        long nativeVersion, queryVersion;
        lock (snapshotGate)
        {
            nativeVersion = nativeSnapshotVersion;
            queryVersion = ++querySnapshotVersion;
        }
        var snapshot = await QueryFeatures(host => host.GetSnapshotAsync(), beforeAdmission).ConfigureAwait(false);
        lock (snapshotGate)
        {
            if (nativeVersion == nativeSnapshotVersion && queryVersion == querySnapshotVersion) PublishSnapshot(snapshot);
        }
        return snapshot;
    }
    private void ObserveSnapshot(WindowSnapshot snapshot)
    {
        lock (snapshotGate)
        {
            nativeSnapshotVersion++;
            PublishSnapshot(snapshot);
        }
    }
    private void PublishSnapshot(WindowSnapshot snapshot)
    {
        if (snapshot.State == WindowState.Normal) Volatile.Write(ref lastNormalSnapshot, snapshot);
        Volatile.Write(ref lastSnapshot, snapshot);
    }

    public ValueTask SetSizeAsync(LogicalSize size, CancellationToken beforeAdmission = default)
    {
        FeatureValidation.Size(size);
        return MutateFeatures(WindowCapabilities.None, host => host.SetClientSizeAsync(size), beforeAdmission);
    }
    public ValueTask SetPositionAsync(PhysicalPoint position, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Position, host => host.SetPositionAsync(position), beforeAdmission);
    public ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints, CancellationToken beforeAdmission = default)
    {
        FeatureValidation.Constraints(constraints);
        return MutateFeatures(WindowCapabilities.SizeConstraints, host => host.SetSizeConstraintsAsync(constraints), beforeAdmission);
    }
    public ValueTask SetStateAsync(WindowState state, CancellationToken beforeAdmission = default)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        var capability = state switch
        {
            WindowState.Minimized => WindowCapabilities.Minimize,
            WindowState.Maximized => WindowCapabilities.Maximize,
            WindowState.Fullscreen => WindowCapabilities.Fullscreen,
            _ => WindowCapabilities.None
        };
        return MutateFeatures(capability, host => host.SetStateAsync(state), beforeAdmission);
    }
    public ValueTask SetVisibleAsync(bool visible, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Visibility, host => host.SetVisibleAsync(visible), beforeAdmission);
    public ValueTask SetDecorationsAsync(bool decorated, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Decorations, host => host.SetDecorationsAsync(decorated), beforeAdmission);
    public ValueTask SetResizableAsync(bool resizable, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Resizable, host => host.SetResizableAsync(resizable), beforeAdmission);
    public ValueTask SetAlwaysOnTopAsync(bool alwaysOnTop, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.AlwaysOnTop, host => host.SetAlwaysOnTopAsync(alwaysOnTop), beforeAdmission);
    public ValueTask SetEnabledAsync(bool enabled, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Enabled, host => host.SetEnabledAsync(enabled), beforeAdmission);
    public ValueTask SetFocusableAsync(bool focusable, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Focusable, host => host.SetFocusableAsync(focusable), beforeAdmission);
    public ValueTask CenterAsync(CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Position, host => host.CenterAsync(), beforeAdmission);
    public ValueTask SetEffectsAsync(WindowEffect effect, CancellationToken beforeAdmission = default)
    {
        if (!Enum.IsDefined(effect)) throw new ArgumentOutOfRangeException(nameof(effect));
        return MutateFeatures(WindowCapabilities.Effects, host => host.SetEffectsAsync(effect), beforeAdmission);
    }

    private ValueTask MutateFeatures(WindowCapabilities required, Func<IWindowFeaturesHost, ValueTask> action,
        CancellationToken beforeAdmission) => Mutate(host =>
    {
        if (host is not IWindowFeaturesHost features || (features.Capabilities & required) != required)
            throw new NotSupportedException("The window backend does not support this operation.");
        return action(features);
    }, beforeAdmission);

    private async ValueTask<T> QueryFeatures<T>(Func<IWindowFeaturesHost, ValueTask<T>> query, CancellationToken beforeAdmission)
    {
        beforeAdmission.ThrowIfCancellationRequested();
        var host = await hostReady.Task.ConfigureAwait(false);
        var pending = await Dispatcher.InvokeAsync(() =>
        {
            if (IsClosed) throw new ObjectDisposedException(nameof(DesktopWindow));
            return host is IWindowFeaturesHost features ? query(features)
                : throw new NotSupportedException("The window backend does not expose state queries.");
        }, beforeAdmission).ConfigureAwait(false);
        return await pending.ConfigureAwait(false);
    }

    private sealed class WindowSubscription(DesktopWindow owner, Action<WindowEvent> callback) : IDisposable
    {
        private Action<WindowEvent>? listener = callback;
        public void Invoke(WindowEvent value) => Volatile.Read(ref listener)?.Invoke(value);
        public void Detach() => Interlocked.Exchange(ref listener, null);
        public void Dispose()
        {
            Detach();
            lock (owner.subscribersGate) owner.subscribers.Remove(this);
        }
    }
}

internal static class FeatureValidation
{
    internal static void Size(LogicalSize size)
    {
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(size));
    }
    internal static void Rect(LogicalRect bounds)
    {
        if (!double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y)) throw new ArgumentOutOfRangeException(nameof(bounds));
        Size(new(bounds.Width, bounds.Height));
    }
    internal static void Constraints(WindowSizeConstraints constraints)
    {
        ArgumentNullException.ThrowIfNull(constraints);
        if (constraints.Minimum is { } minimum) Size(minimum);
        if (constraints.Maximum is { } maximum) Size(maximum);
        if (constraints.Minimum is { } min && constraints.Maximum is { } max && (min.Width > max.Width || min.Height > max.Height))
            throw new ArgumentException("Minimum size must not exceed maximum size.", nameof(constraints));
    }
    internal static void WebView(WebViewOptions options)
    {
        if (options.UserAgent is { } userAgent && userAgent.Any(c => c is '\0' or '\r' or '\n'))
            throw new ArgumentException("A user agent cannot contain nulls or line breaks.", nameof(options));
        if (options.Source is { IsAbsoluteUri: false }) throw new ArgumentException("The source must be absolute.", nameof(options));
        if (options.Context is not { } context) return;
        if (options.ProfileDirectory is not null) throw new ArgumentException("Choose Context or ProfileDirectory, not both.", nameof(options));
        if (context.Language is { } language && language.Any(c => c is '\0' or '\r' or '\n'))
            throw new ArgumentException("A language cannot contain nulls or line breaks.", nameof(options));
        ArgumentNullException.ThrowIfNull(context.AdditionalBrowserArguments);
        if (context.AdditionalBrowserArguments.Any(argument => argument is null || argument.Contains('\0', StringComparison.Ordinal)))
            throw new ArgumentException("Browser argument tokens cannot contain nulls.", nameof(options));
        if (context.Proxy is { } proxy && (!proxy.IsAbsoluteUri || string.IsNullOrEmpty(proxy.Host)
            || proxy.UserInfo.Length != 0 || proxy.Query.Length != 0 || proxy.Fragment.Length != 0 || proxy.AbsolutePath != "/"
            || proxy.Scheme is not "http" and not "https" and not "socks5"))
            throw new ArgumentException("A proxy requires an http, https or socks5 server origin without credentials.", nameof(options));
        if (string.IsNullOrWhiteSpace(context.ProfileId) || context.ProfileId is "." or ".."
            || context.ProfileId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("ProfileId must contain ASCII letters, digits, hyphens or underscores.", nameof(options));
        if (context.Ephemeral && context.Directory is not null)
            throw new ArgumentException("Ephemeral contexts do not accept a persistent directory.", nameof(options));
        if (!context.Ephemeral && context.Directory is not null && !Path.IsPathFullyQualified(context.Directory))
            throw new ArgumentException("A custom persistent profile root must be absolute.", nameof(options));
    }
    internal static WebViewOptions SnapshotWebView(WebViewOptions options)
    {
        if (!Enum.IsDefined(options.ExternalDrop)) throw new ArgumentOutOfRangeException(nameof(options), "The external drop mode is not defined.");
        WebView(options);
        return options.Context is { } context ? options with
        {
            Context = context with { AdditionalBrowserArguments = context.AdditionalBrowserArguments.ToArray() }
        } : options;
    }
}
