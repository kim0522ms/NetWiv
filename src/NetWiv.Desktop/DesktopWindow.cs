namespace NetWiv.Desktop;

public sealed partial class DesktopWindow : IAsyncDisposable, IDocumentOwner
{
    private readonly DesktopSession session;
    private readonly DocumentSession document;
    private readonly TaskCompletionSource<IWindowHost> hostReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int closed;
    private int closedNotification;
    private Task? closing;
    private Task<bool>? closeRequest;
    private readonly object closeGate = new();
    private readonly CancellationTokenSource closedLifetime = new();
    private readonly TimeSpan closeDeferralTimeout;
    private Exception? lastCloseRequestFailure;
    internal DesktopWindow(DesktopSession session, string id, EndpointRegistry endpoints, EndpointPermissions permissions,
        TimeSpan? closeDeferralTimeout = null)
    {
        this.session = session;
        Id = id;
        WebViewId = GetPrimaryWebViewId(id);
        this.closeDeferralTimeout = closeDeferralTimeout ?? TimeSpan.FromSeconds(30);
        Lifetime = closedLifetime.Token;
        document = new DocumentSession(this, endpoints, permissions);
        WebView = new DesktopWebView(this, document);
        Callbacks = new WebViewCallbacks
        {
            CommitDocument = (uri, nonce, features) => { using var scope = UiExecutionContext.Suppress(); WebView.InvalidateInputEvents(); return document.Commit(uri, nonce, features); },
            MessageReceived = message => { using var scope = UiExecutionContext.Suppress(); document.Receive(message); },
            BorrowedMessageReceived = document.ReceiveBorrowed,
            InvalidateDocument = () => { using var scope = UiExecutionContext.Suppress(); Invalidate(); },
            Closed = OnClosed,
            CloseRequested = QueueCloseRequest,
            WindowChanged = QueueWindowChanged,
            WebViewFocusChanged = WebView.QueueFocusChanged,
            FileDrag = WebView.QueueFileDrag
        };
    }

    /// <summary>Identifies this window within its session. Use WebViewId to target the primary view.</summary>
    public string Id { get; }
    /// <summary>The primary view. Child views have their own navigation and document lifetime.</summary>
    public DesktopWebView WebView { get; }
    internal DesktopSession Session => session;
    internal int WaitingForStreamCredit => document.WaitingForStreamCredit;
    internal Task<IWindowHost> HostReady => hostReady.Task;
    /// <summary>Identifies the primary view for routing document messages.</summary>
    public string WebViewId { get; }
    /// <summary>Computes the primary view ID without opening a window.</summary>
    public static string GetPrimaryWebViewId(string windowId) => windowId + ":main";
    /// <summary>Cancelled when the window closes. Navigation alone does not cancel this token.</summary>
    public CancellationToken Lifetime { get; }
    /// <summary>Capture this token for work tied to the current primary document. Read it again after navigation.</summary>
    public CancellationToken DocumentLifetime => document.Lifetime;
    /// <summary>Checks that the window is open and the primary document still matches the supplied epoch.</summary>
    public bool IsDocumentCurrent(string epoch) => !IsClosed && document.IsCurrent(epoch);
    string IDocumentOwner.WindowId => Id;
    string IDocumentOwner.WebViewId => WebViewId;
    Uri IDocumentOwner.LocalBase => LocalBase;
    ValueTask IDocumentOwner.DeliverAsync(string epoch, string documentNonce, string script) => DeliverAsync(epoch, documentNonce, script);
    Task IDocumentOwner.NotifyDocumentClosedAsync(string documentNonce, string script) => NotifyDocumentClosedAsync(documentNonce, script);
    void IDocumentOwner.FailIfRunning(Exception error) => FailIfRunning(error);
    void IDocumentOwner.OnDocumentInvalidated(string epoch)
    {
        WebView.InvalidateInputEvents();
        session.NotifyDocumentInvalidated(WebViewId, epoch);
    }
    /// <summary>Acquire a deferral inside this handler before starting asynchronous work.</summary>
    public event EventHandler<WindowClosingEventArgs>? Closing;
    /// <summary>Reports an exception during a close request. A veto is not a failure.</summary>
    public event EventHandler<WindowCloseFailedEventArgs>? CloseRequestFailed;
    /// <summary>The last recorded close request exception, or null if none has been recorded.</summary>
    public Exception? LastCloseRequestFailure => Volatile.Read(ref lastCloseRequestFailure);
    /// <summary>The UI dispatcher shared by windows in the same session.</summary>
    public IUiDispatcher Dispatcher => session.Dispatcher;
    /// <summary>Exposes the native window host after creation.</summary>
    /// <exception cref="InvalidOperationException">The native window is not ready.</exception>
    public IWindowHost Host => hostReady.Task.IsCompletedSuccessfully ? hostReady.Task.Result
        : throw new InvalidOperationException("The native window is not ready.");
    internal Uri LocalBase => session.LocalAssetBase;
    internal WebViewCallbacks Callbacks { get; }
    internal void Attach(IWindowHost host) => hostReady.TrySetResult(host);
    internal void CreationFailed(Exception error) => hostReady.TrySetException(error);
    internal void Invalidate() { WebView.InvalidateInputEvents(); document.Invalidate(); }
    internal void FailIfRunning(Exception error)
    {
        if (session.State == DesktopSessionState.Running) session.Fail(error);
    }

    /// <summary>Updates the native title on the UI dispatcher.</summary>
    /// <param name="title">New window title.</param>
    /// <param name="beforeAdmission">Cancels before the dispatcher admits the operation.</param>
    /// <exception cref="ArgumentNullException">The title is null.</exception>
    /// <exception cref="InvalidOperationException">The window is closed or the session is stopping.</exception>
    public ValueTask SetTitleAsync(string title, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        return Mutate(host => host.SetTitleAsync(title), beforeAdmission);
    }

    /// <summary>Requests new window dimensions. Both dimensions must be positive.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Width or height is zero or negative.</exception>
    public ValueTask SetBoundsAsync(int width, int height, CancellationToken beforeAdmission = default)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        return Mutate(host => host.SetBoundsAsync(width, height), beforeAdmission);
    }

    /// <summary>Asks the native host to show the window. Use FocusAsync to request focus.</summary>
    public ValueTask ShowAsync(CancellationToken beforeAdmission = default) => Mutate(host => host.ShowAsync(), beforeAdmission);
    /// <summary>Requests focus from the native host. The operating system controls activation.</summary>
    public ValueTask FocusAsync(CancellationToken beforeAdmission = default) => Mutate(host => host.FocusAsync(), beforeAdmission);
    /// <summary>Navigates the primary view. Recheck document identity before delivering results from earlier work.</summary>
    /// <param name="destination">Absolute URI without embedded credentials.</param>
    /// <param name="beforeAdmission">Cancels before admission to the UI dispatcher.</param>
    /// <exception cref="ArgumentException">The URI is relative or includes user information.</exception>
    public ValueTask NavigateAsync(Uri destination, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.IsAbsoluteUri || destination.UserInfo.Length != 0)
            throw new ArgumentException("Navigation requires an absolute URL without credentials.", nameof(destination));
        return Mutate(host => host.WebView.NavigateAsync(destination), beforeAdmission);
    }

    private async ValueTask Mutate(Func<IWindowHost, ValueTask> action, CancellationToken beforeAdmission)
    {
        beforeAdmission.ThrowIfCancellationRequested();
        var host = await hostReady.Task.ConfigureAwait(false);
        var operation = await Dispatcher.InvokeAsync(() =>
        {
            if (Volatile.Read(ref closed) != 0 || session.State != DesktopSessionState.Running)
                throw new InvalidOperationException("The window is closed or stopping.");
            return action(host);
        }, beforeAdmission).ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }

    internal async ValueTask DeliverAsync(string epoch, string documentNonce, string script)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = await hostReady.Task.ConfigureAwait(false);
        var operation = await Dispatcher.InvokeAsync(() =>
        {
            if (Volatile.Read(ref closed) != 0 || !document.IsCurrent(epoch)) return ValueTask.CompletedTask;
            return host.WebView.EvaluateDocumentAsync(new GuardedDocumentScript(host.WebView, documentNonce, script));
        }).ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }

    async ValueTask IDocumentOwner.DeliverJsonAsync(string epoch, string documentNonce, JsonDelivery delivery)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = await hostReady.Task.ConfigureAwait(false);
        var operation = await Dispatcher.InvokeAsync(() => Volatile.Read(ref closed) == 0 && document.IsCurrent(epoch)
            ? delivery.DeliverAsync(host.WebView, epoch, documentNonce) : ValueTask.CompletedTask).ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
    async ValueTask IDocumentOwner.DeliverBinaryAsync(string epoch, string documentNonce, BinaryDeliveryBuffer delivery, long sequence, ReadOnlyMemory<byte> bytes)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = await hostReady.Task.ConfigureAwait(false);
        var operation = await Dispatcher.InvokeAsync(() => Volatile.Read(ref closed) == 0 && document.IsCurrent(epoch)
            ? delivery.DeliverAsync(host.WebView, sequence, bytes) : ValueTask.CompletedTask).ConfigureAwait(false);
        await operation.ConfigureAwait(false);
    }

    internal async Task NotifyDocumentClosedAsync(string documentNonce, string script)
    {
        using var scope = UiExecutionContext.System();
        try
        {
            var host = await hostReady.Task.ConfigureAwait(false);
            var operation = await Dispatcher.InvokeAsync(() => host.WebView.EvaluateDocumentAsync(new GuardedDocumentScript(host.WebView, documentNonce, script))).ConfigureAwait(false);
            await operation.ConfigureAwait(false);
        }
        catch { /* Best effort during navigation/teardown; the script also validates its old nonce. */ }
    }

    /// <summary>Closes directly without raising Closing. Use RequestCloseAsync to allow a veto or deferred save.</summary>
    public ValueTask CloseAsync()
    {
        lock (closeGate)
        {
            if (closing is null || (closing.IsCompleted && !IsClosed)) closing = CloseCoreAsync();
            return new ValueTask(closing);
        }
    }

    /// <summary>Requests a close with event veto and asynchronous deferrals. CloseAsync bypasses this policy.</summary>
    public ValueTask<bool> RequestCloseAsync()
    {
        lock (closeGate)
        {
            if (closeRequest is null || closeRequest.IsCompleted) closeRequest = RequestCloseCoreAsync();
            return new ValueTask<bool>(closeRequest);
        }
    }

    private async Task<bool> RequestCloseCoreAsync()
    {
        await Task.Yield();
        if (Volatile.Read(ref closed) != 0) return true;
        var args = new WindowClosingEventArgs();
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                try { if (Volatile.Read(ref closed) == 0) Closing?.Invoke(this, args); }
                finally { args.Seal(); }
                return true;
            }).ConfigureAwait(false);
            await args.Completed.WaitAsync(closeDeferralTimeout, closedLifetime.Token).ConfigureAwait(false);
            if (args.Cancel) return false;
            await CloseAsync().ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { return IsClosed; }
        catch (Exception error)
        {
            Volatile.Write(ref lastCloseRequestFailure, error);
            try
            {
                await Dispatcher.InvokeSystemAsync(() =>
                {
                    using var scope = UiExecutionContext.Suppress();
                    CloseRequestFailed?.Invoke(this, new WindowCloseFailedEventArgs(error));
                    return true;
                }).ConfigureAwait(false);
            }
            catch (Exception notificationError) { FailIfRunning(notificationError); }
            throw;
        }
    }

    private void QueueCloseRequest()
    {
        try { Dispatcher.Post(() => _ = ObserveCloseRequestAsync()); }
        catch (InvalidOperationException error) { FailIfRunning(error); }
    }

    private async Task ObserveCloseRequestAsync()
    {
        try { await RequestCloseAsync().ConfigureAwait(false); }
        catch { /* RequestCloseCoreAsync records the error and vetoes native destruction. */ }
    }

    private async Task CloseCoreAsync()
    {
        await Task.Yield();
        var admitted = await Dispatcher.InvokeAsync(() =>
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return false;
            CancelWindowLifetime();
            Invalidate();
            return true;
        }).ConfigureAwait(false);
        if (!admitted) return;
        using var scope = UiExecutionContext.System();
        Exception? cleanupError = null;
        try { await CloseChildrenAsync().ConfigureAwait(false); }
        catch (Exception error) { cleanupError = error; }
        try
        {
            IWindowHost? host = null;
            try { host = await hostReady.Task.ConfigureAwait(false); }
            catch when (hostReady.Task.IsFaulted || hostReady.Task.IsCanceled) { /* Creation owns its failure and native rollback. */ }
            if (host is not null)
            {
                var operation = await Dispatcher.InvokeAsync(host.CloseAsync).ConfigureAwait(false);
                await operation.ConfigureAwait(false);
            }
        }
        catch (Exception error) { cleanupError = cleanupError is null ? error : new AggregateException(cleanupError, error); }
        if (cleanupError is not null)
        {
            session.Fail(cleanupError);
            throw cleanupError;
        }
        OnClosed();
    }

    private void OnClosed()
    {
        using var scope = UiExecutionContext.Suppress();
        Interlocked.Exchange(ref closed, 1);
        CancelWindowLifetime();
        Invalidate();
        InvalidateChildren();
        WebView.ClearInputEvents();
        Closing = null;
        CloseRequestFailed = null;
        FileDrag = null;
        Volatile.Write(ref nativeOwner, null);
        ClearSubscribers();
        if (Interlocked.Exchange(ref closedNotification, 1) == 0) session.WindowClosed(this);
    }

    /// <summary>Delegates to CloseAsync and bypasses the close request policy.</summary>
    public ValueTask DisposeAsync() => CloseAsync();

    private int lifetimeCancelled;
    private void CancelWindowLifetime()
    {
        if (Interlocked.Exchange(ref lifetimeCancelled, 1) == 0) _ = ObserveLifetimeCancellationAsync();
    }
    private async Task ObserveLifetimeCancellationAsync()
    {
        try { await closedLifetime.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { FailIfRunning(error); }
    }
}

public sealed class WindowCloseFailedEventArgs(Exception error) : EventArgs
{
    public Exception Error { get; } = error;
}

public sealed class WindowClosingEventArgs : EventArgs
{
    private readonly object gate = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int outstanding = 1;
    private bool sealedEvent;
    private int cancelled;
    /// <summary>Set to true before the last deferral completes to keep the window open.</summary>
    public bool Cancel { get => Volatile.Read(ref cancelled) != 0; set => Volatile.Write(ref cancelled, value ? 1 : 0); }
    internal Task Completed => completion.Task;

    /// <summary>Acquire during event dispatch; complete after the asynchronous decision.</summary>
    public WindowCloseDeferral GetDeferral()
    {
        lock (gate)
        {
            if (sealedEvent) throw new InvalidOperationException("Close deferrals must be acquired during event dispatch.");
            outstanding++;
        }
        return new WindowCloseDeferral(CompleteOne);
    }

    internal void Seal()
    {
        lock (gate) sealedEvent = true;
        CompleteOne();
    }

    private void CompleteOne()
    {
        lock (gate)
        {
            if (--outstanding == 0) completion.TrySetResult();
        }
    }
}

public sealed class WindowCloseDeferral : IDisposable
{
    private Action? complete;
    internal WindowCloseDeferral(Action complete) => this.complete = complete;
    /// <summary>Releases this deferral. Repeated calls have no effect.</summary>
    public void Complete() => Interlocked.Exchange(ref complete, null)?.Invoke();
    public void Dispose() => Complete();
}
