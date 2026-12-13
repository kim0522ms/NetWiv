namespace NetWiv.Desktop;

public sealed partial class DesktopWindow
{
    private readonly object subscribersGate = new();
    private List<WindowSubscription>? subscribers;
    private WindowSnapshot? lastSnapshot;
    private WindowSnapshot? lastNormalSnapshot;
    private readonly object snapshotGate = new();
    private long nativeSnapshotVersion;
    private long querySnapshotVersion;
    /// <summary>Most recently published window state, or null before the first snapshot. Use GetSnapshotAsync to query the host.</summary>
    public WindowSnapshot? LastSnapshot => Volatile.Read(ref lastSnapshot);
    /// <summary>Last snapshot in the normal state, or null if none was observed. Use it to preserve restore bounds while maximized.</summary>
    public WindowSnapshot? LastNormalSnapshot => Volatile.Read(ref lastNormalSnapshot);
    /// <summary>Indicates that the window has closed. A pending request can still be vetoed.</summary>
    public bool IsClosed => Volatile.Read(ref closed) != 0;
    /// <summary>Receives window changes on the dispatcher. Unsubscribe when the consumer is disposed.</summary>
    public event Action<WindowEvent>? Changed;

    /// <summary>Registers a listener for window changes.</summary>
    /// <returns>Dispose this handle to detach the listener.</returns>
    /// <exception cref="ObjectDisposedException">The window has already closed.</exception>
    public IDisposable Subscribe(Action<WindowEvent> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        var subscription = new WindowSubscription(this, listener);
        lock (subscribersGate)
        {
            if (IsClosed) throw new ObjectDisposedException(nameof(DesktopWindow));
            (subscribers ??= []).Add(subscription);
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
                lock (subscribersGate) snapshot = subscribers?.ToArray() ?? [];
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
        lock (subscribersGate)
        {
            if (subscribers is not null)
            {
                foreach (var subscriber in subscribers) subscriber.Detach();
                subscribers = null;
            }
        }
        Changed = null;
    }

    /// <summary>Queries the current host before using optional window operations.</summary>
    /// <returns>The supported flags, or None when the host exposes no window features.</returns>
    public async ValueTask<WindowCapabilities> GetCapabilitiesAsync(CancellationToken beforeAdmission = default)
    {
        var host = await hostReady.Task.ConfigureAwait(false);
        return await Dispatcher.InvokeAsync(() => (host as IWindowFeaturesHost)?.Capabilities ?? WindowCapabilities.None,
            beforeAdmission).ConfigureAwait(false);
    }

    /// <summary>Queries native window state. A newer native event takes precedence when updating LastSnapshot.</summary>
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

    /// <summary>Requests client area size in logical units. Position uses physical coordinates.</summary>
    public ValueTask SetSizeAsync(LogicalSize size, CancellationToken beforeAdmission = default)
    {
        FeatureValidation.Size(size);
        return MutateFeatures(WindowCapabilities.None, host => host.SetClientSizeAsync(size), beforeAdmission);
    }
    /// <summary>Requests physical screen coordinates. Check the Position capability before moving a window.</summary>
    public ValueTask SetPositionAsync(PhysicalPoint position, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Position, host => host.SetPositionAsync(position), beforeAdmission);
    /// <summary>Applies validated size limits. Requires the SizeConstraints capability.</summary>
    public ValueTask SetSizeConstraintsAsync(WindowSizeConstraints constraints, CancellationToken beforeAdmission = default)
    {
        FeatureValidation.Constraints(constraints);
        return MutateFeatures(WindowCapabilities.SizeConstraints, host => host.SetSizeConstraintsAsync(constraints), beforeAdmission);
    }
    /// <summary>Checks Minimize, Maximize or Fullscreen support for the requested state before dispatch.</summary>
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
    /// <summary>Shows or hides the window without closing it. Requires the Visibility capability.</summary>
    public ValueTask SetVisibleAsync(bool visible, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Visibility, host => host.SetVisibleAsync(visible), beforeAdmission);
    /// <summary>Requests native window decorations. Requires the Decorations capability.</summary>
    public ValueTask SetDecorationsAsync(bool decorated, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Decorations, host => host.SetDecorationsAsync(decorated), beforeAdmission);
    /// <summary>Controls whether the user can resize the window. Requires the Resizable capability.</summary>
    public ValueTask SetResizableAsync(bool resizable, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Resizable, host => host.SetResizableAsync(resizable), beforeAdmission);
    /// <summary>Requests topmost placement. Requires the AlwaysOnTop capability.</summary>
    public ValueTask SetAlwaysOnTopAsync(bool alwaysOnTop, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.AlwaysOnTop, host => host.SetAlwaysOnTopAsync(alwaysOnTop), beforeAdmission);
    /// <summary>Changes the enabled state without changing visibility. Requires the Enabled capability.</summary>
    public ValueTask SetEnabledAsync(bool enabled, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Enabled, host => host.SetEnabledAsync(enabled), beforeAdmission);
    /// <summary>Controls focus eligibility. Use FocusAsync to request focus after enabling it.</summary>
    public ValueTask SetFocusableAsync(bool focusable, CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Focusable, host => host.SetFocusableAsync(focusable), beforeAdmission);
    /// <summary>Requests native centering. Requires the Position capability.</summary>
    public ValueTask CenterAsync(CancellationToken beforeAdmission = default) =>
        MutateFeatures(WindowCapabilities.Position, host => host.CenterAsync(), beforeAdmission);
    /// <summary>Applies a window effect after checking the Effects capability.</summary>
    /// <exception cref="NotSupportedException">The backend does not support effects.</exception>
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
        private DesktopWindow? window = owner;
        private Action<WindowEvent>? listener = callback;
        public void Invoke(WindowEvent value) => Volatile.Read(ref listener)?.Invoke(value);
        public DesktopWindow? Detach()
        {
            Interlocked.Exchange(ref listener, null);
            return Interlocked.Exchange(ref window, null);
        }
        public void Dispose()
        {
            var target = Detach();
            if (target is null) return;
            lock (target.subscribersGate) target.subscribers?.Remove(this);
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
