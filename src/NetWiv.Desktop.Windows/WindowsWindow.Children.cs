using System.Runtime.InteropServices;
using System.Text.Json;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IChildWebViewFactory
{
    private WindowsWindow? _parent;
    private LogicalRect _childBounds;
    private readonly HashSet<WindowsWindow> _children = [];
    private readonly TaskCompletionSource _nativeClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _waitingForChildren;
    internal Task NativeClosed => _nativeClosed.Task;

    public ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default) =>
        CreateWebViewAsync(options, bounds, callbacks, false, beforeAdmission);

    public async ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds, WebViewCallbacks callbacks, bool initiallyFocused, CancellationToken beforeAdmission = default)
    {
        ValidateChildBounds(bounds);
        Task<IWindowHost> creation = await _backend.Dispatcher.InvokeAsync(() =>
        {
            ThrowIfClosed();
            var child = new WindowsWindow(_backend, new WindowOptions { Id = _options.Id + "/child", Width = 1, Height = 1 }, options, callbacks)
            { _parent = this, _childBounds = bounds, _initialChildFocus = initiallyFocused };
            _children.Add(child);
            Task<IWindowHost> operation = child.CreateAsync();
            _backend.TrackCreation(operation);
            return operation;
        }, beforeAdmission).ConfigureAwait(false);
        WindowsWindow host = (WindowsWindow)await creation.ConfigureAwait(false);
        return new WindowsChildWebView(host);
    }

    private static void ValidateChildBounds(LogicalRect bounds)
    {
        if (!double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)
            || bounds.Width <= 0 || bounds.Height <= 0) throw new ArgumentOutOfRangeException(nameof(bounds));
    }

    private void LayoutChild(LogicalRect bounds)
    {
        ValidateChildBounds(bounds);
        double scale = _parent!.Dpi / 96d;
        PhysicalPoint point = DpiCoordinates.ToPhysical(new LogicalPoint(bounds.X, bounds.Y), scale);
        PhysicalSize size = DpiCoordinates.ToPhysical(new LogicalSize(bounds.Width, bounds.Height), scale);
        if (size.Width <= 0 || size.Height <= 0) throw new ArgumentOutOfRangeException(nameof(bounds), "The child must cover at least one physical pixel.");
        NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, point.X, point.Y, size.Width, size.Height, 0x0014));
        Resize();
        _childBounds = bounds;
    }

    private void NotifyPositionChanged()
    {
        if (_controller is not null) NativeMethods.Check(_controller.NotifyParentWindowPositionChanged());
        foreach (WindowsWindow child in _children.ToArray()) if (!child._closed) child.NotifyPositionChanged();
    }

    private void UpdateControllerVisibility(bool visible)
    {
        if (_parent is not null) visible &= NativeMethods.IsWindowVisible(_parent.Handle) && !NativeMethods.IsIconic(_parent.Handle);
        if (_controller is not null) NativeMethods.Check(_controller.SetIsVisible(visible ? 1 : 0));
        foreach (WindowsWindow child in _children.ToArray())
        {
            if (child._closed || child._controller is null) continue;
            NativeMethods.Check(child._controller.SetIsVisible(visible && NativeMethods.IsWindowVisible(child.Handle) ? 1 : 0));
        }
    }

    private void CompleteDestroy()
    {
        foreach (WindowsWindow child in _children.ToArray()) child.Destroy();
        foreach (WindowsWindow owned in _ownedWindows.ToArray()) owned.Destroy();
        if (_nativeInputDepth != 0) return;
        if (!_creationCompleted) return;
        if (_browserOperations.Count != 0)
        {
            if (!_waitingForBrowserOperations) { _waitingForBrowserOperations = true; _ = WaitForBrowserOperationsAsync(); }
            return;
        }
        if (_children.Count == 0 && _ownedWindows.Count == 0) { DestroyNativeResources(); return; }
        if (!_waitingForChildren) { _waitingForChildren = true; _ = WaitForChildrenAsync(); }
    }

    private async Task WaitForChildrenAsync()
    {
        try { await Task.WhenAll(_children.Concat(_ownedWindows).Select(child => child.NativeClosed)); DestroyNativeResources(); }
        catch (Exception error) { _backend.Fail(error); }
    }

    private void ReparentNative(IWindowHost target, LogicalRect bounds)
    {
        _nativeInputDepth++;
        try { ReparentNativeCore(target, bounds); }
        finally { ExitNativeInput(); }
    }

    private void ReparentNativeCore(IWindowHost target, LogicalRect bounds)
    {
        ValidateChildBounds(bounds);
        if (target is not WindowsWindow parent || !ReferenceEquals(parent._backend, _backend) || parent._parent is not null)
            throw new ArgumentException("A child WebView requires a top-level parent from the same Windows session.", nameof(target));
        parent.ThrowIfClosed();
        WindowsWindow original = _parent!;
        LogicalRect previousBounds = _childBounds;
        UiExecutionGuard execution = UiExecutionContext.Capture();
        RevokeCompositionInput();
        execution.Validate();
        ThrowIfClosed();
        parent.ThrowIfClosed();
        nint previous = NativeMethods.SetParent(Handle, parent.Handle);
        if (previous == 0 && Marshal.GetLastPInvokeError() != 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            execution.Validate(); ThrowIfClosed(); parent.ThrowIfClosed();
            _parent = parent;
            LayoutChild(bounds);
            NativeMethods.Check(_controller!.NotifyParentWindowPositionChanged());
            execution.Validate(); ThrowIfClosed(); parent.ThrowIfClosed();
        }
        catch
        {
            try
            {
                if (NativeMethods.SetParent(Handle, original.Handle) == 0 && Marshal.GetLastPInvokeError() != 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                _parent = original;
                LayoutChild(previousBounds);
            }
            catch { _parent = original; Destroy(); }
            throw;
        }
        original._children.Remove(this);
        parent._children.Add(this);
    }

    private async ValueTask RefreshDocumentAsync(CancellationToken closing)
    {
        Task refreshed = await _backend.Dispatcher.InvokeAsync(() =>
        {
            ThrowIfClosed();
            Invalidate();
            long sequence = _sequence;
            bool abandoned = false;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Execute(DocumentIdentityScript, result =>
            {
                try
                {
                    if (abandoned) return;
                    if (_closed || _backend.IsStopping || sequence != _sequence) throw new OperationCanceledException("The document changed during reactivation.");
                    using JsonDocument parsed = JsonDocument.Parse(result);
                    Uri? source = ReadSource(_webView!);
                    if (source is null || !TrustedDocument(parsed.RootElement, source, out string? nonce))
                        throw new InvalidOperationException("The current main document is not ready for reactivation.");
                    _source = source;
                    _contentLoaded = true;
                    Activate(source, nonce!);
                    completion.TrySetResult();
                }
                catch (Exception error) { completion.TrySetException(error); }
            }, error => completion.TrySetException(error));
            return AwaitReactivationAsync(completion.Task, closing, () =>
            {
                abandoned = true;
                if (!_closed && sequence == _sequence) Invalidate();
            });
        }).ConfigureAwait(false);
        await refreshed.ConfigureAwait(false);
    }

    private async Task AwaitReactivationAsync(Task completion, CancellationToken closing, Action abandon)
    {
        try
        {
            if (await Task.WhenAny(completion, NativeClosed).WaitAsync(closing).ConfigureAwait(false) != completion) throw new ObjectDisposedException(nameof(WindowsWindow));
            await completion.ConfigureAwait(false);
        }
        catch
        {
            if (!NativeClosed.IsCompleted)
            {
                try { await _backend.Dispatcher.InvokeSystemAsync(() => { abandon(); return true; }).ConfigureAwait(false); }
                catch (InvalidOperationException) when (NativeClosed.IsCompleted) { }
            }
            throw;
        }
    }

    private sealed class WindowsChildWebView(WindowsWindow host) : IChildWebViewHost, IGuardedBinaryDocumentHost, IJsonDocumentHost, IWebViewFeaturesHost, IWebViewBrowsingDataHost, IWebViewAppearanceHost, IWebViewPrintHost, IWebViewInputHost, INativeWindowHandle
    {
        public nint Handle => host.Handle;
        public string Platform => "windows";
        public IWindowHost Parent => host._parent!;
        public WebViewCapabilities Capabilities => ((IWebViewFeaturesHost)host).Capabilities;
        public ValueTask<WebViewSnapshot> GetSnapshotAsync() => ((IWebViewFeaturesHost)host).GetSnapshotAsync();
        public ValueTask ReloadAsync() => host.ReloadAsync();
        public ValueTask StopAsync() => host.StopAsync();
        public ValueTask GoBackAsync() => host.GoBackAsync();
        public ValueTask GoForwardAsync() => host.GoForwardAsync();
        public ValueTask SetZoomAsync(double factor) => host.SetZoomAsync(factor);
        public ValueTask SetDevToolsAsync(bool open) => host.SetDevToolsAsync(open);
        public ValueTask NavigateAsync(Uri destination) => host.NavigateAsync(destination);
        public ValueTask EvaluateAsync(string script) => host.EvaluateAsync(script);
        public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script) => host.EvaluateDocumentAsync(expectedDocumentNonce, script);
        public ValueTask EvaluateDocumentAsync(GuardedDocumentScript script) => host.EvaluateGuardedDocumentAsync(script, this);
        public ValueTask DeliverBinaryAsync(GuardedBinaryDocumentChunk chunk) => host.DeliverBinaryAsync(chunk, this);
        public bool AcceptsJson(int utf8ByteCount) => host.AcceptsJson(utf8ByteCount);
        public ValueTask DeliverJsonAsync(string epoch, string nonce, string prefix, SerializedJson value)
            => host.DeliverJsonAsync(epoch, nonce, prefix, value);
        public ValueTask SetBoundsAsync(LogicalRect bounds) => host.OnUi(() => host.LayoutChild(bounds));
        public ValueTask SetVisibleAsync(bool visible) => host.SetVisibleAsync(visible);
        public ValueTask ReparentAsync(IWindowHost parent, LogicalRect bounds) => host.OnUi(() => host.ReparentNative(parent, bounds));
        public ValueTask RefreshDocumentAsync() => host.RefreshDocumentAsync(CancellationToken.None);
        public ValueTask RefreshDocumentAsync(CancellationToken closing) => host.RefreshDocumentAsync(closing);
        public BrowsingDataKinds SupportedDataKinds => host.SupportedDataKinds;
        public ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds) => host.ClearBrowsingDataAsync(kinds);
        WebViewAppearanceCapabilities IWebViewAppearanceHost.Capabilities => ((IWebViewAppearanceHost)host).Capabilities;
        WebViewPrintCapabilities IWebViewPrintHost.Capabilities => ((IWebViewPrintHost)host).Capabilities;
        public ValueTask SetUserAgentAsync(string? value) => host.SetUserAgentAsync(value);
        public ValueTask SetBackgroundColorAsync(RgbaColor value) => host.SetBackgroundColorAsync(value);
        public ValueTask ShowPrintDialogAsync(WebViewPrintDialog value) => host.ShowPrintDialogAsync(value);
        public WebViewInputCapabilities InputCapabilities => host.InputCapabilities;
        public ValueTask FocusAsync(WebViewFocusDirection direction) => host.FocusAsync(direction);
        public ValueTask SetExternalDropModeAsync(ExternalDropMode mode) => host.SetExternalDropModeAsync(mode);
        public ValueTask CloseAsync() => host.CloseAsync();
    }
}
