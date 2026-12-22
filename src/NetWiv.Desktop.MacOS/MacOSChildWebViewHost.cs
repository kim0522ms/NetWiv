namespace NetWiv.Desktop.MacOS;

internal sealed partial class MacOSWindowHost
{
    private string? reparentNonce;
    private TaskCompletionSource? refreshCompletion;
    private long abandonedRefreshGeneration = -1;
    private MacOSChildWebViewHost? childOwner;

    private unsafe MacOSWindowHost(MacOSDesktopBackend backend, MacOSWindowHost parent, LogicalRect bounds,
        WebViewOptions options, WebViewCallbacks callbacks)
    {
        _backend = backend; _options = options; _callbacks = callbacks;
        browserContext = backend.AcquireContext(options);
        try
        {
            _root = System.Runtime.InteropServices.GCHandle.Alloc(this);
            _native = AppleNative.ChildCreate(parent._native, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                BuildInitialScript(), browserContext.Native, &NativeCallback, System.Runtime.InteropServices.GCHandle.ToIntPtr(_root));
            if (_native == 0) throw new InvalidOperationException("WK child view creation failed.");
            ApplyBrowserPolicies(options);
            if (options.ExternalDrop != ExternalDropMode.Browser && AppleNative.WebViewDropMode(_native, (int)options.ExternalDrop) == 0)
                throw new InvalidOperationException("WKWebView rejected the external drop mode.");
            ApplyInitialAppearanceOnUi();
        }
        catch { AbortCreation(); throw; }
    }

    private void AbortCreation()
    {
        if (_native != 0) { AppleNative.WindowRelease(_native); _native = 0; }
        if (_root.IsAllocated) _root.Free();
        _backend.ReleaseContext(browserContext);
    }

    public ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds,
        WebViewCallbacks callbacks, CancellationToken beforeAdmission = default) =>
        CreateWebViewAsync(options, bounds, callbacks, false, beforeAdmission);

    public ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds,
        WebViewCallbacks callbacks, bool initiallyFocused, CancellationToken beforeAdmission = default) =>
        _backend.Dispatcher.InvokeAsync<IChildWebViewHost>(() =>
        {
            EnsureOpen(); ValidateBounds(bounds);
            var view = new MacOSWindowHost(_backend, this, bounds, options, callbacks);
            var child = new MacOSChildWebViewHost(this, view);
            view.childOwner = child;
            children.Add(child);
            try
            {
                view.NavigateInitial();
                if (initiallyFocused) view.EnterFocusOnUi(activateParent: false, bestEffort: true);
                return child;
            }
            catch { child.CloseOnUi(); throw; }
        }, beforeAdmission);

    internal void RemoveChild(MacOSChildWebViewHost child) => children.Remove(child);

    internal ValueTask SetChildBoundsAsync(LogicalRect bounds)
    {
        ValidateBounds(bounds);
        return Mutate(() => AppleNative.ChildBounds(_native, bounds.X, bounds.Y, bounds.Width, bounds.Height));
    }
    internal ValueTask SetChildVisibleAsync(bool visible) => Mutate(() => AppleNative.ChildVisible(_native, visible ? 1 : 0));

    internal ValueTask MoveChildAsync(MacOSChildWebViewHost child, MacOSWindowHost target, LogicalRect bounds) =>
        new(_backend.Dispatcher.InvokeAsync(() =>
        {
            EnsureOpen(); target.EnsureOpen(); ValidateBounds(bounds);
            if (!ReferenceEquals(_backend, target._backend)) throw new ArgumentException("The target belongs to another desktop session.", nameof(target));
            reparentNonce = _nonce;
            _nonce = null; _handshakes.Clear(); _documentGeneration++;
            _callbacks.InvalidateDocument();
            ClearBinaryOnUi();
            var result = AppleNative.ChildReparent(_native, target._native, bounds.X, bounds.Y, bounds.Width, bounds.Height);
            if (result < 0)
            {
                child.CloseOnUi();
                throw new InvalidOperationException("WK child view reparenting and native rollback failed.");
            }
            if (result == 0) throw new InvalidOperationException("WK child view reparenting failed; the native parent was restored.");
            child.CurrentParent.RemoveChild(child);
            target.children.Add(child);
            child.CurrentParent = target;
            return true;
        }).AsTask());

    internal async ValueTask RefreshChildDocumentAsync(CancellationToken closing)
    {
        var refresh = await _backend.Dispatcher.InvokeSystemAsync(() =>
        {
            EnsureOpen();
            if (reparentNonce is null || _committed is null) return (Owner: (TaskCompletionSource?)null, Generation: _documentGeneration);
            if (refreshCompletion is not null) throw new InvalidOperationException("A WK document refresh is already pending.");
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            refreshCompletion = completion;
            OnMessage(HandshakePrefix + reparentNonce, _committed, true);
            return (Owner: (TaskCompletionSource?)completion, Generation: _documentGeneration);
        }).ConfigureAwait(false);
        if (refresh.Owner is null) return;
        await AwaitRefreshAsync(refresh.Owner.Task, closing, async () =>
        {
            Interlocked.Exchange(ref abandonedRefreshGeneration, unchecked((long)refresh.Generation));
            await _backend.Dispatcher.InvokeSystemAsync(() =>
            {
                if (_native != 0 && _documentGeneration == refresh.Generation &&
                    (refreshCompletion is null || ReferenceEquals(refreshCompletion, refresh.Owner)))
                {
                    if (ReferenceEquals(refreshCompletion, refresh.Owner)) refreshCompletion = null;
                    foreach (var request in _handshakes.Where(pair => pair.Value.Generation == refresh.Generation).Select(pair => pair.Key).ToArray())
                        _handshakes.Remove(request);
                    _documentGeneration++;
                    _nonce = reparentNonce = null;
                    _callbacks.InvalidateDocument();
                    ClearBinaryOnUi();
                }
                // Native boolean evaluation still owns its forwarding block.
                // Only its authority is retired here; close quiesces callbacks.
                refresh.Owner.TrySetCanceled();
                return true;
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    internal static async ValueTask AwaitRefreshAsync(Task completion, CancellationToken closing, Func<ValueTask> abandon)
    {
        try { await completion.WaitAsync(closing).ConfigureAwait(false); }
        catch (OperationCanceledException) when (closing.IsCancellationRequested && !completion.IsCompleted)
        {
            await abandon().ConfigureAwait(false);
            throw;
        }
    }

    private static void ValidateBounds(LogicalRect bounds)
    {
        if (!double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) || !double.IsFinite(bounds.Width) ||
            !double.IsFinite(bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(bounds));
    }
}

internal sealed class MacOSChildWebViewHost(MacOSWindowHost parent, MacOSWindowHost view) : IChildWebViewHost, IWebViewFeaturesHost,
    IWebViewBrowsingDataHost, IWebViewAppearanceHost, IWebViewPrintHost, IWebViewInputHost, IGuardedBinaryDocumentHost, IJsonDocumentHost
{
    internal MacOSWindowHost CurrentParent { get; set; } = parent;
    public IWindowHost Parent => CurrentParent;
    public WebViewCapabilities Capabilities => view.WebViewCapabilities;
    public ValueTask<WebViewSnapshot> GetSnapshotAsync() => view.GetWebViewSnapshotAsync();
    public ValueTask NavigateAsync(Uri destination) => view.NavigateAsync(destination);
    public ValueTask EvaluateAsync(string script) => view.EvaluateAsync(script);
    public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script) => view.EvaluateDocumentAsync(expectedDocumentNonce, script);
    public ValueTask EvaluateDocumentAsync(GuardedDocumentScript script) => view.EvaluateGuardedDocumentAsync(script, this);
    public bool AcceptsJson(int utf8ByteCount) => view.AcceptsJson(utf8ByteCount);
    public ValueTask DeliverJsonAsync(string epoch, string nonce, string prefix, SerializedJson value) =>
        view.DeliverJsonAsync(epoch, nonce, prefix, value, this);
    public ValueTask DeliverBinaryAsync(GuardedBinaryDocumentChunk chunk) => view.DeliverBinaryAsync(chunk, this);
    public ValueTask SetBoundsAsync(LogicalRect bounds) => view.SetChildBoundsAsync(bounds);
    public ValueTask SetVisibleAsync(bool visible) => view.SetChildVisibleAsync(visible);
    public ValueTask ReparentAsync(IWindowHost parent, LogicalRect bounds) => parent is MacOSWindowHost target
        ? view.MoveChildAsync(this, target, bounds) : throw new ArgumentException("A WK child requires a macOS parent.", nameof(parent));
    public ValueTask RefreshDocumentAsync() => view.RefreshChildDocumentAsync(CancellationToken.None);
    public ValueTask RefreshDocumentAsync(CancellationToken closing) => view.RefreshChildDocumentAsync(closing);
    public ValueTask CloseAsync() => view.CloseAsync();
    internal void CloseOnUi() => view.CloseOnUi();
    public ValueTask ReloadAsync() => view.ReloadAsync();
    public ValueTask StopAsync() => view.StopAsync();
    public ValueTask GoBackAsync() => view.GoBackAsync();
    public ValueTask GoForwardAsync() => view.GoForwardAsync();
    public ValueTask SetZoomAsync(double factor) => view.SetZoomAsync(factor);
    public ValueTask SetDevToolsAsync(bool open) => view.SetDevToolsAsync(open);
    public BrowsingDataKinds SupportedDataKinds => view.SupportedDataKinds;
    public ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds) => view.ClearBrowsingDataAsync(kinds);
    WebViewAppearanceCapabilities IWebViewAppearanceHost.Capabilities => WebViewAppearanceCapabilities.UserAgent | WebViewAppearanceCapabilities.BackgroundColor;
    WebViewPrintCapabilities IWebViewPrintHost.Capabilities => WebViewPrintCapabilities.SystemDialog;
    public ValueTask SetUserAgentAsync(string? userAgent) => view.SetUserAgentAsync(userAgent);
    public ValueTask SetBackgroundColorAsync(RgbaColor color) => view.SetBackgroundColorAsync(color);
    public ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog) => view.ShowPrintDialogAsync(dialog);
    public WebViewInputCapabilities InputCapabilities => view.InputCapabilities;
    public ValueTask FocusAsync(WebViewFocusDirection direction) => ((IWebViewInputHost)view).FocusAsync(direction);
    public ValueTask SetExternalDropModeAsync(ExternalDropMode mode) => ((IWebViewInputHost)view).SetExternalDropModeAsync(mode);
}
