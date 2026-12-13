using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow : IWindowHost, IWebViewHost, IGuardedUtf8DocumentHost, INativeWindowHandle, IWindowFeaturesHost, IWebViewFeaturesHost, IChildWebViewFactory
{
    private const string Handler = "netwiv";
    private const string DocumentProbe = "typeof this.__NETWIV_DOCUMENT_NONCE__==='string'&&typeof this.__NETWIV_DOCUMENT_ORIGIN__==='string'?this.__NETWIV_DOCUMENT_NONCE__+'\\n'+this.__NETWIV_DOCUMENT_ORIGIN__:''";
    private static int callbackRoots;
    internal static int CallbackRootCount => Volatile.Read(ref callbackRoots);
    private const string StartupScript = """
        (function(globalThis){
          if (globalThis!==globalThis.top) return;
          const bytes=new Uint8Array(32);crypto.getRandomValues(bytes);
          const nonce=Array.from(bytes,b=>b.toString(16).padStart(2,'0')).join('');
          Object.defineProperty(globalThis,'__NETWIV_DOCUMENT_NONCE__',{value:nonce});
          Object.defineProperty(globalThis,'__NETWIV_DOCUMENT_ORIGIN__',{value:globalThis.origin});
          const send=globalThis.webkit.messageHandlers.netwiv.postMessage.bind(globalThis.webkit.messageHandlers.netwiv);
          Object.defineProperty(globalThis,'__NETWIV_NATIVE_POST__',{value:message=>send(String(message))});
        })(this);
        """;
    private readonly LinuxDesktopBackend _owner;
    private readonly WebViewCallbacks _callbacks;
    private readonly WebViewOptions _options;
    private readonly List<(nint Object, ulong Id)> _signals = [];
    private readonly HashSet<Evaluation> _evaluations = [];
    private readonly Dictionary<nint, PendingResource> _resources = [];
    private nint _window, _view, _context, _manager, _root, _container;
    private LinuxWindow? _parent;
    private readonly HashSet<LinuxWindow> _children = [];
    private LinuxBrowserContext? _browser;
    private bool _closed;
    private long _navigation;
    private long _activationGeneration;
    private Uri? _committed;
    private DocumentLease? _lease;
    private DocumentLease? _document;
    private DocumentLease? _previousLease;
    private Uri? _previousCommitted;
    public IWebViewHost WebView => this;
    public nint Handle => _window;
    public string Platform => "gtk3";

    internal unsafe LinuxWindow(LinuxDesktopBackend owner, WindowOptions window, WebViewOptions options, WebViewCallbacks callbacks, LinuxWindow? parent = null, LogicalRect bounds = default, bool initiallyFocused = false)
    {
        if (window.Width <= 0 || window.Height <= 0) throw new ArgumentOutOfRangeException(nameof(window));
        if (window.ExcludeFromCapture) throw new NotSupportedException("Capture exclusion requires Windows.");
        ValidateDrop(options.ExternalDrop);
        _owner = owner;
        _callbacks = callbacks;
        _options = options;
        _parent = parent;
        _reservePointer = parent?._reservePointer ?? window.EnableCursorConfinement;
        if (_reservePointer && !owner.SupportsCursorConfinement)
            throw new NotSupportedException("The compositor does not offer pointer constraints.");
        var execution = UiExecutionContext.Capture();
        _root = CreateRoot(this);
        try
        {
            _browser = owner.AcquireContext(options);
            _context = _browser.Handle;
            _window = parent is null ? Native.g_object_ref_sink(Native.gtk_window_new(0)) : parent._window;
            if (_window == 0) throw new InvalidOperationException("GTK could not create a window.");
            InitializeFocusPolicy(window);
            _view = Native.g_object_ref_sink(Native.webkit_web_view_new_with_context(_context));
            if (_window == 0 || _view == 0) throw new InvalidOperationException("GTK could not create a window and WebView.");
            if (_reservePointer)
                Signal(_view, "permission-request", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&DenyPointerLock);
            InitializeFocusGuard();
            _browser.Add(_view, this);
            ApplyBrowserPolicies(options);
            Native.webkit_settings_set_enable_developer_extras(Native.webkit_web_view_get_settings(_view), options.DevTools ? 1 : 0);
            if (options.UserAgent is { } agent) AppearanceNative.webkit_settings_set_user_agent(Native.webkit_web_view_get_settings(_view), agent);
            if (options.BackgroundColor is { } color) ApplyBackground(color);
            if (parent is null)
            {
                Native.gtk_window_set_title(_window, window.Title);
                Native.gtk_window_set_default_size(_window, window.Width, window.Height);
            }
            _manager = Native.webkit_web_view_get_user_content_manager(_view);
            Signal(_manager, "script-message-received::netwiv", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnMessage);
            if (Native.webkit_user_content_manager_register_script_message_handler(_manager, Handler) == 0)
                throw new InvalidOperationException("WebKit rejected the message handler.");
            var script = Native.webkit_user_script_new(StartupScript, 1, 0, 0, 0); // top-frame, document-start
            if (script == 0) throw new InvalidOperationException("WebKit rejected the document bootstrap.");
            Native.webkit_user_content_manager_add_script(_manager, script);
            Native.webkit_user_script_unref(script);
            Signal(_view, "load-changed", (nint)(delegate* unmanaged[Cdecl]<nint, int, nint, void>)&OnLoad);
            Signal(_view, "load-failed", (nint)(delegate* unmanaged[Cdecl]<nint, int, nint, nint, nint, int>)&OnLoadFailed);
            Signal(_view, "web-process-terminated", (nint)(delegate* unmanaged[Cdecl]<nint, int, nint, void>)&OnTerminated);
            if (parent is null)
            {
                Signal(_window, "delete-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&OnDelete);
                _container = Native.g_object_ref_sink(ChildNative.gtk_overlay_new());
                Native.gtk_container_add(_window, _container);
                Native.gtk_container_add(_container, _view);
                InitializeWindowFeatures(window);
                FeatureNative.gtk_widget_show(_container);
            }
            else
            {
                ChildNative.gtk_overlay_add_overlay(parent._container, _view);
                ApplyChildBounds(bounds);
                parent._children.Add(this);
            }
            InitializeInspectorFeatures();
            InitializeInteractions();
            InitializeInput(options.ExternalDrop);
            // Start loading before mapping: showing first can delay WebKit's initial load behind compositor setup.
            Native.webkit_web_view_load_uri(_view, (options.Source ?? new Uri(new Uri("netwiv://app/"), options.LocalPath)).AbsoluteUri);
            if (window.Visible) { FeatureNative.gtk_widget_show(_view); if (parent is null) FeatureNative.gtk_widget_show(_window); }
            execution.Validate(); EnsureLive();
            CompleteInitialFocus(initiallyFocused, execution);
        }
        catch
        {
            CloseOnUi(notify: false);
            throw;
        }
    }

    private void Signal(nint obj, string name, nint callback)
    {
        var id = Native.g_signal_connect_data(obj, name, callback, _root, 0, 0);
        if (id == 0) throw new InvalidOperationException("GTK rejected a signal connection.");
        _signals.Add((obj, id));
    }

    private ValueTask Mutate(Action operation) => new(_owner.Dispatcher.InvokeAsync(() =>
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        operation();
        return true;
    }).AsTask());

    public ValueTask SetTitleAsync(string title) => Mutate(() => Native.gtk_window_set_title(_window, title));
    public ValueTask SetBoundsAsync(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        return Mutate(() => Native.gtk_window_resize(_window, width, height));
    }
    public ValueTask ShowAsync() => Mutate(() => FeatureNative.gtk_widget_show(_window));
    public ValueTask FocusAsync() => Mutate(FocusWindow);
    public ValueTask CloseAsync() => new(_owner.Dispatcher.InvokeAsync(() => { CloseOnUi(); return true; }).AsTask());
    public ValueTask NavigateAsync(Uri destination) => Mutate(() => Native.webkit_web_view_load_uri(_view, destination.AbsoluteUri));
    public ValueTask EvaluateAsync(string script) => EvaluateAsync(script, focus: false);

    private async ValueTask EvaluateAsync(string script, bool focus)
    {
        var document = Volatile.Read(ref _document);
        if (document is null)
        {
            var probe = await await _owner.Dispatcher.InvokeAsync(() => EvaluateOnUi(DocumentProbe));
            if (!ReadProbe(probe, out var nonce, out _)) throw new InvalidOperationException("The WebView has no initialized document.");
            document = new DocumentLease(nonce, -1);
        }
        var expected = document;
        Task<string> execution = await _owner.Dispatcher.InvokeAsync(() =>
        {
            EnsureLive();
            if (expected.Navigation >= 0 && !ReferenceEquals(expected, _document)) throw new OperationCanceledException("The evaluated document was replaced.");
            if (focus) FocusBrowser();
            return EvaluateOnUi("if(this.__NETWIV_DOCUMENT_NONCE__===" + LinuxDesktopBackend.Quote(expected.Nonce) + "){" + script + "}else{throw new Error('The evaluated document was replaced.');}");
        });
        await execution.ConfigureAwait(false);
    }

    public async ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedDocumentNonce);
        Task<string> execution = await _owner.Dispatcher.InvokeAsync(() => _closed ? Task.FromResult(string.Empty) :
            EvaluateOnUi("if(this.__NETWIV_DOCUMENT_NONCE__===" + LinuxDesktopBackend.Quote(expectedDocumentNonce) + "){" + script + "}"));
        await execution.ConfigureAwait(false);
    }

    public ValueTask EvaluateDocumentAsync(GuardedDocumentScript script) => EvaluateGuardedDocumentAsync(script, this);
    private async ValueTask EvaluateGuardedDocumentAsync(GuardedDocumentScript script, IWebViewHost expectedTarget)
    {
        ArgumentNullException.ThrowIfNull(script);
        script.ValidateTarget(expectedTarget);
        Task<string> execution = await _owner.Dispatcher.InvokeAsync(() => _closed ? Task.FromResult(string.Empty)
            : EvaluateOnUi(script.Script, readResult: false));
        await execution.ConfigureAwait(false);
    }

    public ValueTask EvaluateDocumentAsync(GuardedUtf8DocumentScript script) => EvaluateGuardedDocumentAsync(script, this);
    private ValueTask EvaluateGuardedDocumentAsync(GuardedUtf8DocumentScript script, IWebViewHost expectedTarget)
    {
        script.ValidateTarget(expectedTarget);
        // Core has already dispatched, checked the active document and suppressed endpoint
        // execution. Do not enqueue a second UI turn for every 48 KiB chunk.
        if (_owner.Dispatcher.CanContinueOnUiThread())
            return _closed ? ValueTask.CompletedTask : new ValueTask(EvaluateUtf8OnUi(script.Script));
        return QueueUtf8Async(script, expectedTarget);
    }

    private async ValueTask QueueUtf8Async(GuardedUtf8DocumentScript script, IWebViewHost expectedTarget)
    {
        var navigation = Volatile.Read(ref _navigation);
        var generation = Volatile.Read(ref _activationGeneration);
        Task<string> execution = await _owner.Dispatcher.InvokeAsync(() =>
        {
            script.ValidateTarget(expectedTarget);
            if (navigation != _navigation || generation != _activationGeneration)
                throw new OperationCanceledException("The binary delivery document ownership changed.");
            return _closed ? Task.FromResult(string.Empty) : EvaluateUtf8OnUi(script.Script);
        });
        await execution.ConfigureAwait(false);
    }

    private unsafe Task<string> EvaluateUtf8OnUi(ReadOnlyMemory<byte> script)
    {
        EnsureLive();
        var evaluation = new Evaluation(this, _navigation, Native.g_object_ref(_view), Native.g_cancellable_new(), ReadResult: false);
        _evaluations.Add(evaluation);
        _owner.BeginNativeOperation();
        var root = CreateRoot(evaluation);
        // WebKit copies this explicitly sized input during the native call. Core
        // retains the borrowed storage until the normal finish callback completes.
        fixed (byte* bytes = script.Span)
            Native.webkit_web_view_evaluate_javascript_utf8(_view, bytes, script.Length, 0, 0, evaluation.Cancellable,
                (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnEvaluated, root);
        return evaluation.Completion.Task;
    }

    internal unsafe Task<string> EvaluateOnUi(string script, bool readResult = true)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var evaluation = new Evaluation(this, _navigation, Native.g_object_ref(_view), Native.g_cancellable_new(), readResult);
        _evaluations.Add(evaluation);
        _owner.BeginNativeOperation();
        var root = CreateRoot(evaluation);
        Native.webkit_web_view_evaluate_javascript(_view, script, -1, 0, 0, evaluation.Cancellable,
            (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&OnEvaluated, root);
        return evaluation.Completion.Task;
    }

    private void LoadStarted(long navigation)
    {
        if (_closed) return;
        CancelResources(navigation);
        foreach (var evaluation in _evaluations.Where(item => item.Navigation < navigation))
            Native.g_cancellable_cancel(evaluation.Cancellable);
    }

    private void LoadCommitted(long navigation, Uri uri)
    {
        if (!_closed && _navigation == navigation && _committed == uri) _ = ActivateAsync(navigation, uri);
    }

    private async Task RecoverProvisionalAsync(long navigation, Uri source, DocumentLease lease)
    {
        try
        {
            if (!_owner.Dispatcher.IsAdmissionOpen) return;
            var probe = await EvaluateOnUi(DocumentProbe).ConfigureAwait(false);
            // A sandboxed main document retains its navigated URL, but has an opaque security origin.
            // This value was captured before page script could replace the global origin getter.
            if (!ReadProbe(probe, out var nonce, out var origin) || !TrustedOrigin(origin, source)) return;
            await _owner.Dispatcher.InvokeAsync(() =>
            {
                if (_closed || _navigation != navigation || _committed is not null) return false;
                if (nonce != lease.Nonce) { CloseOnUi(); return false; }
                // The actual main document survived. Restore only its prior committed native source.
                _committed = source;
                _ = ActivateAsync(navigation, source);
                return true;
            });
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) when (!_owner.Dispatcher.IsAdmissionOpen) { }
        catch (Exception error) { _owner.Fail(error); }
    }

    private async Task ActivateAsync(long navigation, Uri uri)
    {
        var generation = _activationGeneration;
        try
        {
            if (!_owner.Dispatcher.IsAdmissionOpen) return;
            var probe = await EvaluateOnUi(DocumentProbe).ConfigureAwait(false);
            if (!ReadProbe(probe, out var nonce, out var origin))
            {
                await _owner.Dispatcher.InvokeAsync(() =>
                {
                    if (!_closed && generation == _activationGeneration && navigation == _navigation && uri == _committed) CloseOnUi();
                    return false;
                });
                return;
            }
            await _owner.Dispatcher.InvokeAsync(() =>
            {
                if (_closed || generation != _activationGeneration || !_owner.Dispatcher.IsAdmissionOpen || navigation != _navigation || uri != _committed) return false;
                _document = new DocumentLease(nonce, navigation);
                if (!TrustedOrigin(origin, uri)) return false;
                var activation = _callbacks.CommitDocument(uri, nonce);
                if (activation.IsDeferred) { _lease = null; return false; }
                _lease = _document;
                _ = ObserveActivationAsync(EvaluateOnUi("if(this===this.top&&this.__NETWIV_DOCUMENT_ORIGIN__!=='null'&&this.__NETWIV_DOCUMENT_NONCE__===" +
                    LinuxDesktopBackend.Quote(nonce) + "){" + activation.BootstrapScript + "}"));
                return true;
            });
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) when (!_owner.Dispatcher.IsAdmissionOpen) { }
        catch (Exception error) { if (!_closed && generation == Volatile.Read(ref _activationGeneration)) _owner.Fail(error); }
    }
    private static bool ReadProbe(string probe, out string nonce, out string origin)
    {
        nonce = origin = "";
        if (probe.Length < 66 || probe[64] != '\n' || probe.AsSpan(0, 64).ContainsAnyExcept("0123456789abcdef")) return false;
        nonce = probe[..64]; origin = probe[65..]; return origin.Length != 0;
    }
    private static bool TrustedOrigin(string origin, Uri source) => origin != "null"
        && Uri.TryCreate(origin + "/", UriKind.Absolute, out var captured) && captured.UserInfo.Length == 0 && captured.AbsolutePath == "/"
        && captured.Query.Length == 0 && captured.Fragment.Length == 0 && captured.Scheme.Equals(source.Scheme, StringComparison.OrdinalIgnoreCase)
        && captured.IdnHost.Equals(source.IdnHost, StringComparison.OrdinalIgnoreCase) && captured.Port == source.Port;

    private async Task ObserveActivationAsync(Task<string> operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) _owner.Fail(error); }
    }

    internal void CloseOnUi(bool notify = true)
    {
        if (_closed) return;
        _closed = true;
        RetireFileDrop();
        _activationGeneration++;
        ReleasePointerGrab();
        ClosePrintDialogs();
        foreach (var child in _children.ToArray()) child.CloseOnUi();
        _lease = null;
        _document = null;
        _navigation++;
        foreach (var evaluation in _evaluations) Native.g_cancellable_cancel(evaluation.Cancellable);
        CancelResources();
        foreach (var signal in _signals) Native.g_signal_handler_disconnect(signal.Object, signal.Id);
        _signals.Clear();
        if (_manager != 0)
        {
            Native.webkit_user_content_manager_unregister_script_message_handler(_manager, Handler);
            Native.webkit_user_content_manager_remove_all_scripts(_manager);
        }
        if (_view != 0) { _browser?.Remove(_view); Native.webkit_web_view_stop_loading(_view); Native.gtk_widget_destroy(_view); Native.g_object_unref(_view); _view = 0; }
        if (_parent is null)
        {
            if (_container != 0) { Native.gtk_widget_destroy(_container); Native.g_object_unref(_container); _container = 0; }
            if (_window != 0) { Native.gtk_widget_destroy(_window); Native.g_object_unref(_window); }
        }
        else { _parent._children.Remove(this); _parent = null; }
        _window = 0;
        _browser?.ReleaseUnattached(); _browser = null; _context = 0;
        if (_root != 0) { FreeRoot(_root); _root = 0; }
        _owner.Remove(this);
        if (notify)
        {
            try { _callbacks.InvalidateDocument(); _callbacks.Closed(); }
            catch (Exception error) { _owner.Fail(error); }
        }
    }

    private static LinuxWindow Target(nint root) => (LinuxWindow)GCHandle.FromIntPtr(root).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLoad(nint view, int loadEvent, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try
        {
            if (host._closed) return;
            if (loadEvent == 0)
            {
                host.RevokeFileDrop();
                // Native ingress state changes synchronously. User cancellation/callbacks wait for the queue.
                var navigation = ++host._navigation;
                host._activationGeneration++;
                host._previousLease = host._lease;
                host._previousCommitted = host._committed;
                host._lease = null;
                host._document = null;
                host._committed = null;
                host._callbacks.InvalidateDocument();
                host._owner.Dispatcher.PostSystem(() => host.LoadStarted(navigation));
            }
            else if (loadEvent == 2 && Uri.TryCreate(Native.Utf8(Native.webkit_web_view_get_uri(view)), UriKind.Absolute, out var uri))
            {
                var navigation = host._navigation;
                host._previousLease = null;
                host._previousCommitted = null;
                host._committed = uri;
                host._owner.Dispatcher.PostSystem(() => host.LoadCommitted(navigation, uri));
            }
        }
        catch (Exception error) { host._owner.Fail(error); }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnLoadFailed(nint view, int loadEvent, nint failingUri, nint error, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try
        {
            if (host._lease is { } currentLease)
            {
                host.RevokeFileDrop();
                host._previousLease = currentLease;
                host._previousCommitted = host._committed;
                host._lease = null;
                host._document = null;
                host._committed = null;
                host._navigation++;
                host._activationGeneration++;
                host._callbacks.InvalidateDocument();
            }
            var navigation = host._navigation;
            var lease = host._previousLease;
            var source = host._previousCommitted;
            host._owner.Dispatcher.PostSystem(() =>
            {
                if (host._closed || !host._owner.Dispatcher.IsAdmissionOpen || host._navigation != navigation) return;
                if (loadEvent < 2 && lease is not null && source is not null)
                    _ = host.RecoverProvisionalAsync(navigation, source, lease);
                else host.CloseOnUi();
            });
        }
        catch (Exception failure) { host._owner.Fail(failure); }
        return 1; // Host handles failure; never grant a WebKit-generated error page authority.
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTerminated(nint view, int reason, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try
        {
            host.RetireFileDrop();
            host._lease = null;
            host._document = null;
            host._committed = null;
            host._navigation++;
            host._activationGeneration++;
            host._callbacks.InvalidateDocument();
            host._owner.Dispatcher.PostSystem(() => host.CloseOnUi());
        }
        catch (Exception error) { host._owner.Fail(error); }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnDelete(nint window, nint ev, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try { host._owner.Dispatcher.PostSystem(() =>
        {
            if (host._closed) return;
            if (host._callbacks.CloseRequested is { } requested) requested();
            else host.CloseOnUi();
        }); }
        catch (Exception error) { host._owner.Fail(error); }
        return 1; // Teardown runs after returning to GTK, never inside delete-event.
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnMessage(nint manager, nint result, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try
        {
            if (!host._owner.Dispatcher.IsAdmissionOpen || host._committed is not { } source) return;
            var navigation = host._navigation;
            var text = Native.jsc_value_to_string(Native.webkit_javascript_result_get_js_value(result));
            try
            {
                var bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)text);
                // Keep small controls cheap and avoid oversize rentals for custom endpoint limits.
                if (bytes.Length is >= 32 * 1024 and <= EndpointRegistry.DefaultRequestBytes
                    && host._callbacks.BorrowedMessageReceived is not null)
                {
                    var buffer = ArrayPool<char>.Shared.Rent(bytes.Length);
                    int count;
                    try { count = Encoding.UTF8.GetChars(bytes, buffer); }
                    catch { ArrayPool<char>.Shared.Return(buffer, clearArray: true); throw; }
                    _ = host.QueueBorrowedAsync(buffer, count, source, navigation);
                    return;
                }
                var json = Encoding.UTF8.GetString(bytes);
                host._owner.Dispatcher.Post(() =>
                {
                    if (!host._closed && navigation == host._navigation && source == host._committed)
                        host._callbacks.MessageReceived(new NativeWebMessage(json, source, NativeFrameKind.Unavailable));
                });
            }
            finally { Native.g_free(text); }
        }
        catch (InvalidOperationException) when (!host._owner.Dispatcher.IsAdmissionOpen) { }
        catch (Exception error) { host._owner.Fail(error); }
    }

    private async Task QueueBorrowedAsync(char[] buffer, int count, Uri source, long navigation)
    {
        var started = false;
        try
        {
            // Return on the renting UI thread, before another message can reuse this pool slot.
            // InvokeAsync also reports a queued operation discarded during shutdown.
            await _owner.Dispatcher.InvokeAsync(() =>
            {
                started = true;
                try
                {
                    if (!_closed && navigation == _navigation && source == _committed)
                        _callbacks.BorrowedMessageReceived!(buffer.AsMemory(0, count), source, NativeFrameKind.Unavailable, null);
                    return true;
                }
                finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
            }).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (!started && !_owner.Dispatcher.IsAdmissionOpen) { }
        catch (Exception error) { _owner.Fail(error); }
        finally { if (!started) ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvaluated(nint view, nint result, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var root = GCHandle.FromIntPtr(data);
        var evaluation = (Evaluation)root.Target!;
        var host = evaluation.Host;
        string returned = string.Empty;
        Exception? failure = null;
        var cancelled = false;
        try
        {
            var value = Native.webkit_web_view_evaluate_javascript_finish(view, result, out var error);
            try
            {
                if (host._closed || host._navigation != evaluation.Navigation || Native.g_cancellable_is_cancelled(evaluation.Cancellable) != 0) cancelled = true;
                else if (error != 0) failure = new InvalidOperationException("WebKit JavaScript evaluation failed.");
                else if (evaluation.ReadResult)
                {
                    var text = value == 0 ? 0 : Native.jsc_value_to_string(value);
                    try { returned = Native.Utf8(text); }
                    finally { if (text != 0) Native.g_free(text); }
                }
            }
            finally
            {
                if (value != 0) Native.g_object_unref(value);
                if (error != 0) Native.g_error_free(error);
            }
        }
        catch (Exception error) { failure = error; host._owner.Fail(error); }
        finally
        {
            host._evaluations.Remove(evaluation);
            Native.g_object_unref(evaluation.Cancellable);
            Native.g_object_unref(evaluation.View);
            FreeRoot(data);
            host._owner.EndNativeOperation();
        }
        // Completion releases Core's borrowed UTF8 storage. Native finish and
        // every retained native owner must retire before the caller can reuse it.
        if (cancelled) evaluation.Completion.TrySetCanceled();
        else if (failure is not null) evaluation.Completion.TrySetException(failure);
        else evaluation.Completion.TrySetResult(returned);
    }

    private sealed record Evaluation(LinuxWindow Host, long Navigation, nint View, nint Cancellable, bool ReadResult)
    {
        internal TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed record DocumentLease(string Nonce, long Navigation);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ReleaseRoot(nint data) { using var scope = UiExecutionContext.Suppress(); FreeRoot(data); }
    internal static nint CreateRoot(object value)
    {
        var root = GCHandle.ToIntPtr(GCHandle.Alloc(value));
        Interlocked.Increment(ref callbackRoots);
        return root;
    }
    internal static void FreeRoot(nint data)
    {
        GCHandle.FromIntPtr(data).Free();
        Interlocked.Decrement(ref callbackRoots);
    }
}
