namespace NetWiv.Desktop;

public sealed partial class DesktopWebView : IAsyncDisposable, IDocumentOwner
{
    private DesktopWindow parent;
    private readonly DocumentSession document;
    // Primary views use the host and lifetime of the window and cannot be reparented.
    private sealed class ChildState
    {
        internal readonly TaskCompletionSource<IChildWebViewHost> Host = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly SemaphoreSlim Ownership = new(1, 1);
        internal readonly CancellationTokenSource Lifetime = new();
        internal Task? Closing;
    }
    private readonly ChildState? childState;
    private ChildState Child => childState ?? throw new InvalidOperationException("A child WebView is required.");
    private int closed;
    private long ownershipGeneration;
    private int ownershipParentPublished;
    private int deferredDocumentCommit;
    internal DesktopWebView(DesktopWindow parent, DocumentSession document)
    {
        this.parent = parent;
        this.document = document;
        Id = parent.WebViewId;
        IsPrimary = true;
        Lifetime = parent.Lifetime;
    }
    internal DesktopWebView(DesktopWindow parent, string id, EndpointRegistry endpoints, EndpointPermissions permissions)
    {
        this.parent = parent;
        Id = id;
        childState = new();
        Lifetime = childState.Lifetime.Token;
        document = new DocumentSession(this, endpoints, permissions);
        Callbacks = new WebViewCallbacks
        {
            CommitDocument = CommitChildDocument,
            MessageReceived = message => { using var scope = UiExecutionContext.Suppress(); document.Receive(message); },
            BorrowedMessageReceived = document.ReceiveBorrowed,
            InvalidateDocument = () =>
            {
                using var scope = UiExecutionContext.Suppress();
                Volatile.Write(ref deferredDocumentCommit, 0);
                InvalidateInputEvents();
                document.Invalidate();
            },
            Closed = NativeParentClosed,
            WebViewFocusChanged = QueueFocusChanged,
            FileDrag = QueueFileDrag
        };
    }
    public string Id { get; }
    public bool IsPrimary { get; }
    public DesktopWindow Parent => Volatile.Read(ref parent);
    public bool IsClosed => IsPrimary ? Parent.IsClosed : Volatile.Read(ref closed) != 0;
    public CancellationToken Lifetime { get; }
    public CancellationToken DocumentLifetime => document.Lifetime;
    /// <summary>Captures this view's current ownership independently of its page's navigation/readiness.
    /// Compose IsCurrent and Lifetime with UiExecutionContext.Constrain for every selected-view operation.</summary>
    public WebViewOwnershipAdmission CaptureOwnership()
    {
        var generation = Interlocked.Read(ref ownershipGeneration);
        var owner = Parent;
        var capture = new WebViewOwnershipAdmission(this, owner, generation, Lifetime);
        if (!capture.IsCurrent) throw new OperationCanceledException("The WebView ownership is changing or closed.", Lifetime);
        return capture;
    }
    internal bool IsOwnershipCurrent(DesktopWindow owner, long generation) => !IsClosed && !owner.IsClosed
        && owner.Session.State == DesktopSessionState.Running && !Lifetime.IsCancellationRequested
        && Volatile.Read(ref inputTransitions) == 0 && Interlocked.Read(ref ownershipGeneration) == generation
        && ReferenceEquals(owner, Parent);
    private DocumentActivation CommitChildDocument(Uri uri, string nonce, DocumentTransportFeatures features)
    {
        using var scope = UiExecutionContext.Suppress();
        InvalidateInputEvents();
        if (IsClosed || Parent.IsClosed || Parent.Session.State != DesktopSessionState.Running) return DocumentActivation.Deferred;
        if (Volatile.Read(ref inputTransitions) != 0 && Volatile.Read(ref ownershipParentPublished) == 0)
        {
            Volatile.Write(ref deferredDocumentCommit, 1);
            return DocumentActivation.Deferred;
        }
        return document.Commit(uri, nonce, features);
    }
    public IWebViewHost Host => IsPrimary ? Parent.Host.WebView : Child.Host.Task.IsCompletedSuccessfully ? Child.Host.Task.Result
        : throw new InvalidOperationException("The native WebView is not ready.");
    public IUiDispatcher Dispatcher => Parent.Dispatcher;
    internal WebViewCallbacks Callbacks { get; } = null!;
    internal void Attach(IChildWebViewHost host) => Child.Host.TrySetResult(host);
    internal void CreationFailed(Exception error) { document.Invalidate(); Child.Host.TrySetException(error); }
    public bool IsDocumentCurrent(string epoch) => !IsClosed && document.IsCurrent(epoch);
    string IDocumentOwner.WindowId => Parent.Id;
    string IDocumentOwner.WebViewId => Id;
    Uri IDocumentOwner.LocalBase => Parent.LocalBase;
    void IDocumentOwner.FailIfRunning(Exception error) => Parent.FailIfRunning(error);
    void IDocumentOwner.OnDocumentInvalidated(string epoch)
    {
        InvalidateInputEvents();
        Parent.Session.NotifyDocumentInvalidated(Id, epoch);
    }

    private async ValueTask<IWebViewHost> ReadyAsync() => IsPrimary
        ? (await Parent.HostReady.ConfigureAwait(false)).WebView : await Child.Host.Task.ConfigureAwait(false);
    internal ValueTask<IWebViewHost> WaitForHostAsync() => ReadyAsync();

    public ValueTask NavigateAsync(Uri destination, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.IsAbsoluteUri || destination.UserInfo.Length != 0) throw new ArgumentException("Navigation requires an absolute URL without credentials.", nameof(destination));
        return Mutate(host => host.NavigateAsync(destination), beforeAdmission);
    }
    public ValueTask EvaluateAsync(string script, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(script);
        return Mutate(host => host.EvaluateAsync(script), beforeAdmission);
    }
    private async ValueTask Mutate(Func<IWebViewHost, ValueTask> action, CancellationToken beforeAdmission)
    {
        beforeAdmission.ThrowIfCancellationRequested();
        var host = await ReadyAsync().ConfigureAwait(false);
        var pending = await Dispatcher.InvokeAsync(() =>
        {
            if (IsClosed || Parent.IsClosed || Parent.Session.State != DesktopSessionState.Running) throw new ObjectDisposedException(nameof(DesktopWebView));
            return action(host);
        }, beforeAdmission).ConfigureAwait(false);
        await pending.ConfigureAwait(false);
    }
    public async ValueTask<WebViewCapabilities> GetCapabilitiesAsync(CancellationToken beforeAdmission = default)
    {
        var host = await ReadyAsync().ConfigureAwait(false);
        return await Dispatcher.InvokeAsync(() => (host as IWebViewFeaturesHost)?.Capabilities ?? WebViewCapabilities.None,
            beforeAdmission).ConfigureAwait(false);
    }
    public async ValueTask<WebViewSnapshot> GetSnapshotAsync(CancellationToken beforeAdmission = default)
    {
        var host = await ReadyAsync().ConfigureAwait(false);
        var pending = await Dispatcher.InvokeAsync(() =>
        {
            if (IsClosed) throw new ObjectDisposedException(nameof(DesktopWebView));
            return host is IWebViewFeaturesHost features ? features.GetSnapshotAsync()
                : throw new NotSupportedException("The backend does not expose WebView state.");
        }, beforeAdmission).ConfigureAwait(false);
        return await pending.ConfigureAwait(false);
    }
    private ValueTask Feature(WebViewCapabilities required, Func<IWebViewFeaturesHost, ValueTask> operation, CancellationToken token) =>
        Mutate(host => host is IWebViewFeaturesHost features && (features.Capabilities & required) == required
            ? operation(features) : throw new NotSupportedException("The backend does not support this WebView operation."), token);
    public ValueTask ReloadAsync(CancellationToken token = default) => Feature(WebViewCapabilities.History, host => host.ReloadAsync(), token);
    public ValueTask StopAsync(CancellationToken token = default) => Feature(WebViewCapabilities.History, host => host.StopAsync(), token);
    public ValueTask GoBackAsync(CancellationToken token = default) => Feature(WebViewCapabilities.History, host => host.GoBackAsync(), token);
    public ValueTask GoForwardAsync(CancellationToken token = default) => Feature(WebViewCapabilities.History, host => host.GoForwardAsync(), token);
    public ValueTask SetZoomAsync(double factor, CancellationToken token = default)
    {
        if (!double.IsFinite(factor) || factor <= 0) throw new ArgumentOutOfRangeException(nameof(factor));
        return Feature(WebViewCapabilities.Zoom, host => host.SetZoomAsync(factor), token);
    }
    public ValueTask SetDevToolsAsync(bool open, CancellationToken token = default) => Feature(
        open ? WebViewCapabilities.DevTools : WebViewCapabilities.CloseDevTools, host => host.SetDevToolsAsync(open), token);
    public async ValueTask<BrowsingDataKinds> GetSupportedBrowsingDataAsync(CancellationToken token = default)
    {
        var host = await ReadyAsync().ConfigureAwait(false);
        return await Dispatcher.InvokeAsync(() => (host as IWebViewBrowsingDataHost)?.SupportedDataKinds ?? BrowsingDataKinds.None, token).ConfigureAwait(false);
    }
    public ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds, CancellationToken token = default)
    {
        if ((kinds & ~BrowsingDataKinds.All) != 0 || kinds == BrowsingDataKinds.None) throw new ArgumentOutOfRangeException(nameof(kinds));
        return Mutate(host => host is IWebViewBrowsingDataHost data && (data.SupportedDataKinds & kinds) == kinds
            ? data.ClearBrowsingDataAsync(kinds) : throw new NotSupportedException("The backend does not support these browsing data kinds."), token);
    }
    public ValueTask SetUserAgentAsync(string? userAgent, CancellationToken token = default)
    {
        if (userAgent is not null && userAgent.Any(c => c is '\0' or '\r' or '\n')) throw new ArgumentException("A user agent cannot contain nulls or line breaks.", nameof(userAgent));
        return Mutate(host => host is IWebViewAppearanceHost appearance && appearance.Capabilities.HasFlag(WebViewAppearanceCapabilities.UserAgent)
            ? appearance.SetUserAgentAsync(userAgent) : throw new NotSupportedException("The backend does not support changing the user agent."), token);
    }
    public ValueTask SetBackgroundColorAsync(RgbaColor color, CancellationToken token = default) => Mutate(host =>
        host is IWebViewAppearanceHost appearance && appearance.Capabilities.HasFlag(WebViewAppearanceCapabilities.BackgroundColor)
            ? appearance.SetBackgroundColorAsync(color) : throw new NotSupportedException("The backend does not support changing the WebView background."), token);
    public ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog = WebViewPrintDialog.System, CancellationToken token = default)
    {
        if (!Enum.IsDefined(dialog)) throw new ArgumentOutOfRangeException(nameof(dialog));
        var required = dialog == WebViewPrintDialog.System ? WebViewPrintCapabilities.SystemDialog : WebViewPrintCapabilities.BrowserDialog;
        return Mutate(host => host is IWebViewPrintHost printing && (printing.Capabilities & required) == required
            ? printing.ShowPrintDialogAsync(dialog) : throw new NotSupportedException("The backend does not support this print dialog."), token);
    }
    public ValueTask SetBoundsAsync(LogicalRect bounds, CancellationToken token = default)
    {
        FeatureValidation.Rect(bounds);
        return Mutate(host => host is IChildWebViewHost child ? child.SetBoundsAsync(bounds)
            : throw new NotSupportedException("The primary view follows its window's client bounds."), token);
    }
    public ValueTask SetVisibleAsync(bool visible, CancellationToken token = default) => Mutate(host => host is IChildWebViewHost child
        ? child.SetVisibleAsync(visible) : throw new NotSupportedException("Use window visibility for the primary WebView."), token);

    public async ValueTask ReparentAsync(DesktopWindow destination, LogicalRect bounds, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        FeatureValidation.Rect(bounds);
        if (IsPrimary) throw new NotSupportedException("The primary WebView cannot be reparented.");
        if (!ReferenceEquals(Parent.Session, destination.Session)) throw new ArgumentException("Reparenting requires the same desktop session.", nameof(destination));
        await Child.Ownership.WaitAsync(beforeAdmission).ConfigureAwait(false);
        var source = Parent;
        var reserved = false;
        var invalidated = false;
        var reactivate = false;
        IChildWebViewHost? nativeHost = null;
        try
        {
            if (IsClosed || source.IsClosed || destination.IsClosed) throw new ObjectDisposedException(nameof(DesktopWebView));
            if (ReferenceEquals(source, destination))
            {
                await SetBoundsAsync(bounds, beforeAdmission).ConfigureAwait(false);
                return;
            }
            destination.ReserveChild(this);
            reserved = true;
            var host = nativeHost = await Child.Host.Task.ConfigureAwait(false);
            var target = await destination.HostReady.ConfigureAwait(false);
            var operation = await Dispatcher.InvokeAsync(() =>
            {
                if (IsClosed || source.IsClosed || destination.IsClosed) throw new ObjectDisposedException(nameof(DesktopWebView));
                if (host is not IWebViewFeaturesHost features || !features.Capabilities.HasFlag(WebViewCapabilities.Reparent))
                    throw new NotSupportedException("The backend does not support reparenting.");
                Volatile.Write(ref ownershipParentPublished, 0);
                Volatile.Write(ref deferredDocumentCommit, 0);
                BeginInputTransition();
                Interlocked.Increment(ref ownershipGeneration);
                invalidated = true;
                reactivate = document.CurrentEpoch is not null;
                document.Invalidate();
                using var scope = UiExecutionContext.Suppress();
                return host.ReparentAsync(target, bounds);
            }, beforeAdmission).ConfigureAwait(false);
            await operation.ConfigureAwait(false);
            using var completionScope = UiExecutionContext.Suppress();
            var needsRefresh = await Dispatcher.InvokeAsync(() =>
            {
                if (IsClosed || source.IsClosed || destination.IsClosed) throw new ObjectDisposedException(nameof(DesktopWebView));
                Volatile.Write(ref parent, destination);
                source.RemoveChild(this);
                Volatile.Write(ref ownershipParentPublished, 1);
                return reactivate || Volatile.Read(ref deferredDocumentCommit) != 0;
            }).ConfigureAwait(false);
            if (needsRefresh)
            {
                await RefreshReparentedAsync(() => Dispatcher.InvokeAsync(() => host.RefreshDocumentAsync(Lifetime))).ConfigureAwait(false);
            }
        }
        catch (Exception original)
        {
            using var cleanupScope = UiExecutionContext.Suppress();
            if (invalidated && nativeHost is not null)
            {
                try
                {
                    if (!IsClosed && !source.IsClosed && ReferenceEquals(Parent, source)
                        && ReferenceEquals(nativeHost.Parent, await source.HostReady.ConfigureAwait(false)))
                    {
                        var needsRefresh = await Dispatcher.InvokeSystemAsync(() =>
                        {
                            Volatile.Write(ref ownershipParentPublished, 1);
                            return reactivate || Volatile.Read(ref deferredDocumentCommit) != 0;
                        }).ConfigureAwait(false);
                        if (needsRefresh)
                        {
                            await RefreshReparentedAsync(() => Dispatcher.InvokeSystemAsync(() => nativeHost.RefreshDocumentAsync(Lifetime))).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        var close = await Dispatcher.InvokeSystemAsync(nativeHost.CloseAsync).ConfigureAwait(false);
                        await close.ConfigureAwait(false);
                        NativeParentClosed();
                    }
                }
                catch (Exception cleanupError)
                {
                    NativeParentClosed();
                    Parent.FailIfRunning(new AggregateException("Reparent rollback or cleanup failed.", original, cleanupError));
                }
            }
            if (reserved && !ReferenceEquals(Parent, destination)) destination.RemoveChild(this);
            throw;
        }
        finally
        {
            if (invalidated) EndInputTransition();
            Child.Ownership.Release();
        }
    }

    // A busy renderer delays the handshake but does not invalidate the committed move.
    // Closing the view, its window or the session cancels Lifetime and releases ownership.
    private async Task RefreshReparentedAsync(Func<ValueTask<ValueTask>> refresh)
    {
        try { await (await refresh().ConfigureAwait(false)).ConfigureAwait(false); }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { throw new ObjectDisposedException(nameof(DesktopWebView)); }
    }

    public ValueTask CloseAsync() => CloseAsync(CancellationToken.None);
    /// <summary>Cancels only before the UI turn commits closure. Once committed, native teardown is shared and completes independently of the token.</summary>
    public ValueTask CloseAsync(CancellationToken beforeAdmission)
    {
        if (IsPrimary) throw new NotSupportedException("Close the owning window to dispose its primary WebView.");
        lock (Child)
        {
            if (Child.Closing is not null) return new ValueTask(Child.Closing);
        }
        beforeAdmission.ThrowIfCancellationRequested();
        return new ValueTask(CloseCoreAsync(beforeAdmission));
    }
    private async Task CloseCoreAsync(CancellationToken beforeAdmission)
    {
        await Task.Yield();
        var teardown = await Dispatcher.InvokeAsync(() =>
        {
            beforeAdmission.ThrowIfCancellationRequested();
            lock (Child)
            {
                if (Child.Closing is not null) return Child.Closing;
                if (Interlocked.Exchange(ref closed, 1) != 0) return Task.CompletedTask;
                ClearInputEvents();
                document.Invalidate();
                _ = CancelLifetimeAsync();
                return Child.Closing = CloseCommittedAsync();
            }
        }, beforeAdmission).ConfigureAwait(false);
        await teardown.ConfigureAwait(false);
    }
    private async Task CloseCommittedAsync()
    {
        using var scope = UiExecutionContext.System();
        await Task.Yield();
        await Child.Ownership.WaitAsync().ConfigureAwait(false);
        try
        {
            IChildWebViewHost? host = null;
            try { host = await Child.Host.Task.ConfigureAwait(false); }
            catch when (Child.Host.Task.IsFaulted || Child.Host.Task.IsCanceled) { /* Failed creation owns its native rollback. */ }
            if (host is not null && Volatile.Read(ref nativeClosed) == 0)
            {
                var pending = await Dispatcher.InvokeSystemAsync(host.CloseAsync).ConfigureAwait(false);
                await pending.ConfigureAwait(false);
            }
        }
        finally
        {
            Child.Ownership.Release();
            Parent.RemoveChild(this);
            Parent.Session.RemoveWebView(this);
        }
    }
    internal void NativeParentClosed()
    {
        using var scope = UiExecutionContext.Suppress();
        if (IsPrimary) return;
        Interlocked.Exchange(ref nativeClosed, 1);
        Interlocked.Exchange(ref closed, 1);
        ClearInputEvents();
        document.Invalidate();
        _ = CancelLifetimeAsync();
        Parent.RemoveChild(this);
        Parent.Session.RemoveWebView(this);
    }
    private int nativeClosed;
    private async Task CancelLifetimeAsync()
    {
        try { await Child.Lifetime.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { Parent.FailIfRunning(error); }
    }
    async ValueTask IDocumentOwner.DeliverAsync(string epoch, string nonce, string script)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = await ReadyAsync().ConfigureAwait(false);
        var pending = await Dispatcher.InvokeSystemAsync(() => !IsClosed && IsDocumentCurrent(epoch)
            ? host.EvaluateDocumentAsync(new GuardedDocumentScript(host, nonce, script)) : ValueTask.CompletedTask).ConfigureAwait(false);
        await pending.ConfigureAwait(false);
    }
    async ValueTask IDocumentOwner.DeliverJsonAsync(string epoch, string nonce, JsonDelivery delivery)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = await ReadyAsync().ConfigureAwait(false);
        var pending = await Dispatcher.InvokeSystemAsync(() => !IsClosed && IsDocumentCurrent(epoch)
            ? delivery.DeliverAsync(host, epoch, nonce) : ValueTask.CompletedTask).ConfigureAwait(false);
        await pending.ConfigureAwait(false);
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
    async ValueTask IDocumentOwner.DeliverBinaryAsync(string epoch, string nonce, BinaryDeliveryBuffer delivery, long sequence, ReadOnlyMemory<byte> bytes)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = await ReadyAsync().ConfigureAwait(false);
        var pending = await Dispatcher.InvokeSystemAsync(() => !IsClosed && IsDocumentCurrent(epoch)
            ? delivery.DeliverAsync(host, sequence, bytes) : ValueTask.CompletedTask).ConfigureAwait(false);
        await pending.ConfigureAwait(false);
    }
    async Task IDocumentOwner.NotifyDocumentClosedAsync(string nonce, string script)
    {
        using var scope = UiExecutionContext.System();
        try
        {
            var host = await ReadyAsync().ConfigureAwait(false);
            var pending = await Dispatcher.InvokeSystemAsync(() => host.EvaluateDocumentAsync(new GuardedDocumentScript(host, nonce, script))).ConfigureAwait(false);
            await pending.ConfigureAwait(false);
        }
        catch { /* Best effort during native navigation/teardown; the captured nonce remains mandatory. */ }
    }
    public ValueTask DisposeAsync() => CloseAsync();
}

/// <summary>A single ownership generation of one exact WebView object. Page navigation does not revoke it;
/// admitted cross-parent moves and object closure do. This is a constraint, never a grant of guest authority.</summary>
public sealed class WebViewOwnershipAdmission
{
    private readonly long generation;
    internal WebViewOwnershipAdmission(DesktopWebView webView, DesktopWindow parent, long generation, CancellationToken lifetime)
        => (WebView, Parent, this.generation, Lifetime) = (webView, parent, generation, lifetime);
    public DesktopWebView WebView { get; }
    public DesktopWindow Parent { get; }
    public CancellationToken Lifetime { get; }
    public bool IsCurrent => WebView.IsOwnershipCurrent(Parent, generation);
}
