using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using System.Text.Json;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IWindowHost, IWebViewHost, INativeWindowHandle, IGuardedBinaryDocumentHost, IJsonDocumentHost
{
    private const uint Style = 0x00CF0000;
    private static readonly ConcurrentDictionary<nint, WindowsWindow> Windows = new();
    private readonly WindowsDesktopBackend _backend;
    private readonly WindowOptions _options;
    private readonly WebViewOptions _webOptions;
    private readonly WebViewCallbacks _callbacks;
    private readonly bool _useCompositionHosting;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource _resourceLifetime = new();
    private readonly Dictionary<long, PendingResource> _resources = [];
    private readonly HashSet<object> _scriptCallbacks = [];
    private ICoreWebView2Environment? _environment;
    private ICoreWebView2Controller? _controller;
    private ICoreWebView2? _webView;
    private EnvironmentCompletedHandler? _environmentHandler;
    private ControllerCompletedHandler? _controllerHandler;
    private AddScriptCompletedHandler? _scriptHandler;
    private WebMessageReceivedHandler? _messageHandler;
    private WebResourceRequestedHandler? _resourceHandler;
    private NavigationStartingHandler? _navigationHandler;
    private ContentLoadingHandler? _contentHandler;
    private NavigationCompletedHandler? _navigationCompletedHandler;
    private ProcessFailedHandler? _processHandler;
    private NewWindowHandler? _newWindowHandler;
    private EventRegistrationToken _messageToken, _resourceToken, _navigationToken, _contentToken, _processToken, _newWindowToken;
    private EventRegistrationToken _navigationCompletedToken;
    private bool _closed;
    private bool _nativeDestroyed;
    private long _sequence;
    private long _requestId;
    private ulong _navigationId;
    private bool _contentLoaded;
    private Uri? _source;
    private string? _activatedNonce;
    private string? _committedNonce;
    private Uri? _committedSource;
    private string? _ephemeralProfile;
    private bool _creationCompleted;
    private BrowserProcessExitedHandler? _browserExitedHandler;
    private EventRegistrationToken _browserExitedToken;
    private readonly TaskCompletionSource _browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IEnvironment5? _browserEnvironment;
    private bool _controllerStarted;
    private EnvironmentOptions? _environmentOptions;
    private string? _reservedProfile;
    private SemaphoreSlim? _profilePolicyGate;
    internal bool IsWaitingForBrowserPolicy { get; private set; }

    internal WindowsWindow(WindowsDesktopBackend backend, WindowOptions options, WebViewOptions webOptions, WebViewCallbacks callbacks)
    {
        _useCompositionHosting = backend.ResolveCompositionHosting(webOptions.ExternalDrop);
        _backend = backend; _options = options; _webOptions = webOptions; _callbacks = callbacks;
    }

    public IWebViewHost WebView => this;
    internal ICoreWebView2 CoreWebView => _webView ?? throw new ObjectDisposedException(nameof(WindowsWindow));
    public nint Handle { get; private set; }
    public string Platform => "windows";
    internal bool IsAlive => !_closed && Handle != 0;

    internal async Task<IWindowHost> CreateAsync()
    {
        UiExecutionGuard execution = UiExecutionContext.Capture();
        if (_options.Width <= 0 || _options.Height <= 0) throw new ArgumentOutOfRangeException(nameof(_options), "Window dimensions must be positive.");
        try
        {
            ValidateInitialFocusPolicy();
            // Reserve shared profile policy before creating an HWND or a WebView2 owner.
            string profile = ResolveProfile();
            var bounds = new Rect { Right = _options.Width, Bottom = _options.Height };
            if (_parent is null) NativeMethods.Check(NativeMethods.AdjustWindowRectExForDpi(ref bounds, Style, false, 0, 96));
            Handle = NativeMethods.CreateWindow(InitialExtendedStyle, _backend.WindowClassName, _options.Title, _parent is null ? Style : 0x46000000,
                _parent is null ? unchecked((int)0x80000000) : 0, _parent is null ? unchecked((int)0x80000000) : 0,
                bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, _parent?.Handle ?? 0, 0, NativeMethods.GetModuleHandle(null), 0);
            if (Handle == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            Windows[Handle] = this;
            if (_options.ExcludeFromCapture)
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
                    throw new NotSupportedException("Capture exclusion requires Windows 10 version 2004 or newer.");
                if (NativeMethods.SetWindowDisplayAffinity(Handle, 0x11) == 0 ||
                    NativeMethods.GetWindowDisplayAffinity(Handle, out var affinity) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                if (affinity != 0x11) throw new NotSupportedException("Capture exclusion was not applied.");
            }
            if (_parent is null) InitializeWindowNative(); else LayoutChild(_childBounds);
            _environment = AcquireProfileEnvironment();
            if (_environment is null)
            {
                var environmentReady = new TaskCompletionSource<ICoreWebView2Environment>(TaskCreationOptions.RunContinuationsAsynchronously);
                _environmentHandler = new EnvironmentCompletedHandler((error, environment) => Complete(environmentReady, error, environment));
                NativeMethods.Check(WebView2Loader.CreateCoreWebView2EnvironmentWithOptions(null, profile, _environmentOptions, _environmentHandler));
                _environment = await environmentReady.Task;
            }
            execution.Validate();
            _environmentHandler = null;
            if (_closed) { Release(_environment); _environment = null; }
            ThrowIfClosed();
            if (_ephemeralProfile is not null)
            {
                _browserEnvironment = _environment as IEnvironment5 ?? throw new NotSupportedException("Temporary browser profiles require WebView2 BrowserProcessExited support.");
                _browserExitedHandler = new BrowserProcessExitedHandler(() => _browserExited.TrySetResult());
                NativeMethods.Check(_browserEnvironment.AddBrowserProcessExited(_browserExitedHandler, out _browserExitedToken));
            }
            if ((_webOptions.Context?.BrowserExtensionsEnabled == true && _environmentOptions?.ExtensionsRead != true)
                || (_webOptions.Context?.FluentScrollbars == true && _environmentOptions?.ScrollbarsRead != true))
                throw new NotSupportedException("WebView2 did not consume the requested environment policy.");
            if (_useCompositionHosting) await CreateCompositionAsync();
            else
            {
                var controllerReady = new TaskCompletionSource<ICoreWebView2Controller>(TaskCreationOptions.RunContinuationsAsynchronously);
                _controllerHandler = new ControllerCompletedHandler((error, controller) => Complete(controllerReady, error, controller));
                NativeMethods.Check(_environment!.CreateCoreWebView2Controller(Handle, _controllerHandler));
                _controllerStarted = true;
                _controller = await controllerReady.Task;
            }
            execution.Validate();
            _controllerHandler = null;
            if (_closed) { _controller!.Close(); Release(_controller); _controller = null; _composition = null; ThrowIfClosed(); }
            NativeMethods.Check(_controller!.GetCoreWebView2(out _webView));
            if (_webView is null) throw new InvalidOperationException("WebView2 returned no browser.");
            InitializeComposition();
            InitializeInput();
            InitializeBrowsingData();
            NativeMethods.Check(_webView.GetSettings(out ICoreWebView2Settings? settings));
            try
            {
                NativeMethods.Check(settings!.SetDevToolsEnabled(_webOptions.DevTools ? 1 : 0));
                if (_webOptions.JavaScriptEnabled is bool script) NativeMethods.Check(settings.SetScriptEnabled(script ? 1 : 0));
                InitializeAppearance(settings);
            }
            finally { Release(settings); }
            if (_parent is null) SetEffectNative(_options.Effect);
            if (_webOptions.BackgroundColor is { } background) SetBackgroundNative(background);
            Resize();
            _messageHandler = new WebMessageReceivedHandler(OnMessage);
            _resourceHandler = new WebResourceRequestedHandler(OnResource);
            _navigationHandler = new NavigationStartingHandler(OnNavigation);
            _contentHandler = new ContentLoadingHandler(OnContent);
            _navigationCompletedHandler = new NavigationCompletedHandler(OnNavigationCompleted);
            _processHandler = new ProcessFailedHandler(() => Guard(() =>
            {
                Invalidate();
                FailBrowserOperations(new InvalidOperationException("The WebView2 process failed."));
                _backend.Dispatcher.PostSystem(Destroy);
            }));
            _newWindowHandler = new NewWindowHandler();
            NativeMethods.Check(_webView.AddWebMessageReceived(_messageHandler, out _messageToken));
            NativeMethods.Check(_webView.AddWebResourceRequested(_resourceHandler, out _resourceToken));
            NativeMethods.Check(_webView.AddWebResourceRequestedFilter("*", WebResourceContext.All));
            NativeMethods.Check(_webView.AddNavigationStarting(_navigationHandler, out _navigationToken));
            NativeMethods.Check(_webView.AddContentLoading(_contentHandler, out _contentToken));
            NativeMethods.Check(_webView.AddNavigationCompleted(_navigationCompletedHandler, out _navigationCompletedToken));
            NativeMethods.Check(_webView.AddProcessFailed(_processHandler, out _processToken));
            NativeMethods.Check(_webView.AddNewWindowRequested(_newWindowHandler, out _newWindowToken));
            var scriptReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _scriptHandler = new AddScriptCompletedHandler((error, _) => { if (error < 0) scriptReady.TrySetException(Marshal.GetExceptionForHR(error)!); else scriptReady.TrySetResult(); return 0; });
            NativeMethods.Check(_webView.AddScriptToExecuteOnDocumentCreated(SupportsSharedReplies ? DocumentStartWithReplies : DocumentStartScript, _scriptHandler));
            await scriptReady.Task;
            execution.Validate();
            _scriptHandler = null;
            ThrowIfClosed();
            // Different backend UI threads may share this native profile. Keep the
            // short settings/navigation commit serialized without holding registry locks.
            if (_webOptions.Context?.GeneralAutofillEnabled is not null && _profilePolicyGate is { } policyGate)
            {
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                using var revoked = execution.RegisterCancellation(waiting.Cancel);
                IsWaitingForBrowserPolicy = true;
                try { await policyGate.WaitAsync(waiting.Token); }
                finally { IsWaitingForBrowserPolicy = false; }
                try { execution.Validate(); ThrowIfClosed(); NavigateInitialWithPolicies(execution); }
                finally { policyGate.Release(); }
            }
            else NavigateInitialWithPolicies(execution);
            if (_parent is null) _backend.WindowReady(this);
            return this;
        }
        catch { Destroy(); throw; }
        finally { using var cleanup = UiExecutionContext.Suppress(); _creationCompleted = true; if (_closed) CompleteDestroy(); }
    }

    private static int Complete<T>(TaskCompletionSource<T> target, int error, T? value) where T : class
    {
        if (error < 0) target.TrySetException(Marshal.GetExceptionForHR(error)!);
        else if (value is null) target.TrySetException(new InvalidOperationException("WebView2 returned a null object."));
        else target.TrySetResult(value);
        return 0;
    }

    private static readonly string DocumentStartWithReplies = DocumentStartScript + SharedReplyScript;

    private const string DocumentStartScript = """
        (() => {
          const host = this;
          if (host !== host.top) return;
          const bytes = new Uint8Array(24); crypto.getRandomValues(bytes);
          const nonce = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
          Object.defineProperty(host, '__NETWIV_DOCUMENT_NONCE__', {value: nonce});
          Object.defineProperty(host, '__NETWIV_DOCUMENT_ORIGIN__', {value: host.origin});
          const webview = host.chrome.webview;
          const post = (json, file, message = JSON.parse(json)) => file === undefined ? webview.postMessage(message)
            : webview.postMessageWithAdditionalObjects(message, [file]);
          post.supportsFileObjects = typeof webview.postMessageWithAdditionalObjects === 'function';
          Object.defineProperty(host, '__NETWIV_NATIVE_POST__', {value: Object.freeze(post)});
          host.chrome.webview.postMessage({__netwivDocumentReady: true});
        })();
        """;

    private int OnNavigation(nint sender, INavigationStartingArgs args) => Guard(() =>
    {
        _loading = true;
        NativeMethods.Check(args.GetNavigationId(out ulong id));
        if (_navigationId != id) { Invalidate(); _navigationId = id; }
    }, args);

    private int OnContent(nint sender, IContentLoadingArgs args) => Guard(() =>
    {
        if (_closed || _backend.IsStopping) return;
        NativeMethods.Check(args.GetNavigationId(out ulong id));
        NativeMethods.Check(args.GetIsErrorPage(out int error));
        if (_closed || id != _navigationId || error != 0) return;
        _source = ReadSource(_webView!);
        _contentLoaded = _source is not null;
        long sequence = _sequence;
        if (_source is { } source) _backend.Dispatcher.PostSystem(() => ReadDocumentNonce(sequence, source));
    }, args);

    private int OnNavigationCompleted(nint sender, INavigationCompletedArgs args) => Guard(() =>
    {
        NativeMethods.Check(args.GetIsSuccess(out int success));
        NativeMethods.Check(args.GetNavigationId(out ulong id));
        if (id == _navigationId) _loading = false;
        if (_closed || _backend.IsStopping || success != 0 || id != _navigationId || _committedSource is null || _committedNonce is null) return;
        long sequence = _sequence;
        Uri source = _committedSource;
        string nonce = _committedNonce;
        // A failed provisional navigation can leave the old document alive. Its nonce, rather
        // than the failed destination's native Source, identifies the document to reactivate.
        _backend.Dispatcher.PostSystem(() =>
        {
            if (_closed || _backend.IsStopping || sequence != _sequence || _activatedNonce is not null) return;
            Execute(DocumentIdentityScript, result =>
            {
                if (_closed || _backend.IsStopping || sequence != _sequence || _activatedNonce is not null) return;
                using JsonDocument parsed = JsonDocument.Parse(result);
                if (!TrustedDocument(parsed.RootElement, source, out string? actualNonce) || actualNonce != nonce) return;
                _source = source;
                _contentLoaded = true;
                Activate(source, nonce);
            });
        });
    }, args);

    private int OnMessage(nint sender, nint args)
    {
        try { ReceiveMessage(args); }
        catch (JsonException) { } // Ignore malformed or excessively nested control messages as at admission.
        catch (Exception error) { _backend.Fail(error); }
        return 0;
    }

    // The callback borrows ICoreWebView2WebMessageReceivedEventArgs for this stack frame.
    // Slots 3 and 4 return CoTaskMem strings. A full COM projection is needed only for files.
    private unsafe void ReceiveMessage(nint args)
    {
        if (_closed || _backend.IsStopping || !_contentLoaded || _source is null) return;
        var slots = *(nint**)args;
        nint sourcePointer = 0, jsonPointer = 0;
        NativeMethods.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)slots[3])(args, &sourcePointer));
        Uri? source;
        try
        {
            var url = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)sourcePointer);
            if (url.SequenceEqual(_source.AbsoluteUri)) source = _source;
            else if (!Uri.TryCreate(url.ToString(), UriKind.Absolute, out source) || !SameOrigin(source, _source)) return;
        }
        finally { Marshal.FreeCoTaskMem(sourcePointer); }
        NativeMethods.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)slots[4])(args, &jsonPointer));
        if (jsonPointer == 0) return;
        using var message = new WebMessageText(jsonPointer);
        ReadOnlyMemory<char> json = message.Memory;
        long capturedSequence = _sequence;
        string? filePath = null;
        // Normal messages are parsed once at admission. Only document control messages
        // and attached file requests need inspection while these event args are live.
        if (json.Span.Contains("__netwiv", StringComparison.Ordinal) || json.Span.Contains("desktop.webview.getFilePath", StringComparison.Ordinal))
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            // White-label publishing rewrites managed string literals together with
            // the bootstrap script. UTF-8 data blobs do not participate in that pass.
            if (root.TryGetProperty("__netwivBufferReady", out var ticket))
            {
                _replies?.Confirm(root, ticket);
                return;
            }
            if (root.TryGetProperty("__netwivDocumentReady", out _))
            {
                // A queued guest envelope cannot choose the actual main document nonce.
                _backend.Dispatcher.PostSystem(() => ReadDocumentNonce(capturedSequence, source));
                return;
            }
            if (root.TryGetProperty("endpoint"u8, out var endpoint) && endpoint.ValueKind == JsonValueKind.String &&
                endpoint.ValueEquals("desktop.webview.getFilePath"u8))
            {
                var attached = UniqueComInterfaceMarshaller<ICoreWebView2WebMessageReceivedEventArgs>.ConvertToManaged((void*)args);
                try { if (attached is not null) filePath = ReadBrowserFilePath(attached); }
                finally { Release(attached); }
            }
        }
        // Receive only validates/queues work. Endpoint execution remains on the guarded
        // dispatcher, outside the WebView2 callback.
        if (!_closed && !_backend.IsStopping && capturedSequence == _sequence && _activatedNonce is not null)
        {
            if (_callbacks.BorrowedMessageReceived is { } receive) receive(json, source, NativeFrameKind.MainFrame, filePath);
            else _callbacks.MessageReceived(new NativeWebMessage(json.ToString(), source, NativeFrameKind.MainFrame) { BrowserFilePath = filePath });
        }
    }

    // WebView2 gives the caller ownership of this UTF-16 allocation. Wrapping it
    // for JsonDocument.Parse avoids a second, large managed UTF-16 copy.
    private sealed unsafe class WebMessageText(nint pointer) : MemoryManager<char>
    {
        private readonly int length = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)pointer).Length;
        private nint address = pointer;
        public override Span<char> GetSpan()
        {
            ObjectDisposedException.ThrowIf(address == 0, this);
            return new Span<char>((void*)address, length);
        }
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > (uint)GetSpan().Length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
            return new MemoryHandle((char*)address + elementIndex);
        }
        public override void Unpin() { }
        protected override void Dispose(bool disposing) => Marshal.FreeCoTaskMem(Interlocked.Exchange(ref address, 0));
    }

    private void ReadDocumentNonce(long sequence, Uri source)
    {
        if (_closed || _backend.IsStopping || sequence != _sequence || !_contentLoaded || _activatedNonce is not null) return;
        Execute(DocumentIdentityScript, result =>
        {
            if (_closed || _backend.IsStopping || sequence != _sequence || _activatedNonce is not null) return;
            Uri? actualSource = ReadSource(_webView!);
            if (actualSource is null || _source is null || !SameOrigin(actualSource, source) || !SameOrigin(actualSource, _source)) return;
            using JsonDocument parsed = JsonDocument.Parse(result);
            if (!TrustedDocument(parsed.RootElement, actualSource, out string? nonce)) return;
            Activate(actualSource, nonce!);
        });
    }

    // Returning a primitive avoids page-controlled Object.prototype.toJSON during
    // WebView2 result serialization. Both captured values are immutable primitives.
    private const string DocumentIdentityScript = "typeof this.__NETWIV_DOCUMENT_NONCE__==='string'&&typeof this.__NETWIV_DOCUMENT_ORIGIN__==='string'?this.__NETWIV_DOCUMENT_NONCE__+'\\n'+this.__NETWIV_DOCUMENT_ORIGIN__:null";

    private static bool TrustedDocument(JsonElement document, Uri nativeSource, out string? nonce)
    {
        nonce = null;
        if (document.ValueKind != JsonValueKind.String) return false;
        string? identity = document.GetString();
        if (identity is null || identity.Length is < 50 or > 8192 || identity.IndexOf('\n') != 48 || identity.LastIndexOf('\n') != 48) return false;
        string candidate = identity[..48];
        if (candidate.Any(c => !char.IsAsciiHexDigit(c))) return false;
        // WebMessage.Source is a URL, including for CSP-sandboxed opaque documents.
        // Only the immutable engine origin captured before page script can attest origin.
        if (!Uri.TryCreate(identity[49..], UriKind.Absolute, out Uri? origin) || string.IsNullOrEmpty(origin.Host) || !SameOrigin(origin, nativeSource)) return false;
        nonce = candidate;
        return true;
    }

    private void Activate(Uri source, string nonce)
    {
        DocumentActivation activation = _callbacks.CommitDocument(source, nonce);
        _committedNonce = nonce;
        _committedSource = source;
        if (activation.IsDeferred) { _activatedNonce = null; return; }
        _activatedNonce = nonce;
        _activatedEpoch = activation.Epoch;
        NativeMethods.Check(_webView!.ExecuteScript($"if(this.__NETWIV_DOCUMENT_NONCE__ === '{nonce}'){{{activation.BootstrapScript}\n}}", null));
    }

    private void Execute(string script, Action<string> completed, Action<Exception>? failed = null)
    {
        ExecuteScriptCompletedHandler? handler = null;
        handler = new ExecuteScriptCompletedHandler((error, pointer) => Guard(() =>
        {
            string result = Marshal.PtrToStringUni(pointer) ?? "null";
            _scriptCallbacks.Remove(handler!);
            if (_closed || _backend.IsStopping) { failed?.Invoke(new ObjectDisposedException(nameof(WindowsWindow))); return; }
            if (error < 0 && failed is not null) { failed(Marshal.GetExceptionForHR(error)!); return; }
            NativeMethods.Check(error);
            _backend.Dispatcher.PostSystem(() => { using var execution = UiExecutionContext.Suppress(); if (!_closed) completed(result); });
        }));
        _scriptCallbacks.Add(handler);
        try { NativeMethods.Check(_webView!.ExecuteScript(script, handler)); }
        catch { _scriptCallbacks.Remove(handler); throw; }
    }

    private void Invalidate()
    {
        var previous = _resourceLifetime;
        if (!_closed) _resourceLifetime = new();
        _ = CancelResourceHandlersAsync(previous);
        _activatedEpoch = null;
        var replies = _replies;
        _replies = null;
        replies?.Dispose();
        _sequence++; _contentLoaded = false; _activatedNonce = null; _callbacks.InvalidateDocument(); RevokeCompositionInput();
    }

    private static bool SameOrigin(Uri first, Uri second) => first.Scheme == second.Scheme && first.IdnHost == second.IdnHost && first.Port == second.Port;
    private static Uri? ReadSource(ICoreWebView2 webView)
    {
        NativeMethods.Check(webView.GetSource(out nint pointer));
        try { return Uri.TryCreate(Marshal.PtrToStringUni(pointer), UriKind.Absolute, out Uri? uri) ? uri : null; }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    private int OnResource(nint sender, ICoreWebView2WebResourceRequestedEventArgs args) => Guard(() =>
    {
        bool retained = false;
        ICoreWebView2WebResourceRequest? request = null;
        ICoreWebView2HttpRequestHeaders? headers = null;
        try
        {
        NativeMethods.Check(args.GetRequest(out request));
        if (request is null) return;
        NativeMethods.Check(request.GetUri(out nint pointer));
        Uri uri;
        try { uri = new Uri(Marshal.PtrToStringUni(pointer)!); }
        finally { Marshal.FreeCoTaskMem(pointer); }
        if (!uri.IdnHost.Equals("netwiv.localhost", StringComparison.OrdinalIgnoreCase)) return;
        if (_closed || _backend.IsStopping)
        {
            if (_environment is not null) Respond(args, new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty));
            return;
        }
        NativeMethods.Check(request.GetMethod(out pointer));
        string method;
        try { method = Marshal.PtrToStringUni(pointer) ?? "GET"; }
        finally { Marshal.FreeCoTaskMem(pointer); }
        NativeMethods.Check(request.GetHeaders(out headers));
        var captured = new ResourceRequest(uri, method, ReadHeaders(headers), ReadOnlyMemory<byte>.Empty);
        NativeMethods.Check(args.GetDeferral(out IWebViewDeferral? deferral));
        if (deferral is null) throw new InvalidOperationException("WebView2 did not supply a resource deferral.");
        long id = ++_requestId;
        _resources.Add(id, new PendingResource(args, deferral));
        retained = true;
        var token = _resourceLifetime.Token;
        _backend.Dispatcher.PostSystem(() => _ = ResolveResourceAsync(id, captured, token));
        }
        finally { Release(request); Release(headers); if (!retained) Release(args); }
    });

    private async Task ResolveResourceAsync(long id, ResourceRequest request, CancellationToken cancellation)
    {
        using var execution = UiExecutionContext.Suppress();
        if (!_resources.ContainsKey(id)) return;
        ResourceResponse response;
        try
        {
            if (_closed || _backend.IsStopping || cancellation.IsCancellationRequested) response = new(410, "text/plain", ReadOnlyMemory<byte>.Empty);
            else if (request.Uri.Scheme != "https" || !request.Uri.IsDefaultPort) response = new(400, "text/plain", ReadOnlyMemory<byte>.Empty);
            else if (request.Method is not ("GET" or "HEAD")) response = new(405, "text/plain", ReadOnlyMemory<byte>.Empty);
            else if (_webOptions.ResourceHandler is null) response = new(404, "text/plain", ReadOnlyMemory<byte>.Empty);
            else response = await _webOptions.ResourceHandler(request, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { response = new(410, "text/plain", ReadOnlyMemory<byte>.Empty); }
        catch { response = new(500, "text/plain", ReadOnlyMemory<byte>.Empty); }
        bool transferred = false;
        try
        {
            await _backend.Dispatcher.InvokeSystemAsync(() =>
            {
                if (!_resources.Remove(id, out PendingResource? pending)) return false;
                try
                {
                    if (_closed || _backend.IsStopping || cancellation.IsCancellationRequested)
                        Respond(pending.Args, new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty));
                    else
                    {
                        bool head = request.Method == "HEAD";
                        Respond(pending.Args, response, head, cancellation, () => transferred = true);
                    }
                }
                finally
                {
                    try { NativeMethods.Check(pending.Deferral.Complete()); }
                    finally { try { Release(pending.Deferral); } finally { Release(pending.Args); } }
                }
                return true;
            }).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (_closed || _backend.IsStopping) { }
        catch (Exception error) { _backend.Fail(error); }
        finally
        {
            if (!transferred && response.BodyStream is { } body) await body.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void Respond(ICoreWebView2WebResourceRequestedEventArgs args, ResourceResponse response, bool head = false,
        CancellationToken cancellation = default, Action? transfer = null)
    {
        var headers = new StringBuilder();
        AddHeader(headers, "Content-Type", response.ContentType);
        long length = response.RepresentationLength(head);
        AddHeader(headers, "Content-Length", length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (response.Headers is not null) foreach (var header in response.Headers)
            if (!header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) AddHeader(headers, header.Key, header.Value);
        var stream = !head && length > 0 && response.BodyStream is { } source
            ? new ReadOnlyComStream(source, length, cancellation)
            : new ReadOnlyComStream(head ? ReadOnlyMemory<byte>.Empty : response.Body);
        if (!head && length > 0) transfer?.Invoke();
        try
        {
            NativeMethods.Check(_environment!.CreateWebResourceResponse(stream, response.Status, "NetWiv", headers.ToString(), out ICoreWebView2WebResourceResponse? nativeResponse));
            try { NativeMethods.Check(args.SetResponse(nativeResponse!)); }
            finally { Release(nativeResponse); }
        }
        catch { stream.Abort(); throw; }
    }

    private static void AddHeader(StringBuilder target, string name, string value)
    {
        if (name.Contains('\r') || name.Contains('\n') || value.Contains('\r') || value.Contains('\n')) throw new InvalidOperationException("Resource headers cannot contain a newline.");
        target.Append(name).Append(": ").Append(value).Append("\r\n");
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ReadHeaders(ICoreWebView2HttpRequestHeaders? headers)
    {
        var result = new List<KeyValuePair<string, string>>();
        if (headers is null) return result;
        NativeMethods.Check(headers.GetIterator(out ICoreWebView2HttpHeadersCollectionIterator? iterator));
        if (iterator is null) return result;
        try
        {
        NativeMethods.Check(iterator.GetHasCurrentHeader(out int current));
        while (current != 0)
        {
            NativeMethods.Check(iterator.GetCurrentHeader(out nint name, out nint value));
            try { result.Add(new(Marshal.PtrToStringUni(name) ?? "", Marshal.PtrToStringUni(value) ?? "")); }
            finally { Marshal.FreeCoTaskMem(name); Marshal.FreeCoTaskMem(value); }
            NativeMethods.Check(iterator.MoveNext(out current));
        }
        return result;
        }
        finally { Release(iterator); }
    }

    public ValueTask SetTitleAsync(string title) => OnUi(() => NativeMethods.Check(NativeMethods.SetWindowText(Handle, title)));
    public ValueTask SetBoundsAsync(int width, int height) => OnUi(() =>
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Rect bounds = OuterBoundsForClient(Math.Clamp(width, _minimumWidth ?? 1, _maximumWidth ?? int.MaxValue), Math.Clamp(height, _minimumHeight ?? 1, _maximumHeight ?? int.MaxValue));
        NativeMethods.Check(NativeMethods.SetWindowPos(Handle, 0, 0, 0, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x0016));
    });
    public ValueTask ShowAsync() => SetVisibleAsync(true);
    public ValueTask FocusAsync() => OnUi(() => FocusNative(activate: true, bestEffort: false));
    public ValueTask NavigateAsync(Uri destination) => OnUi(() => { Invalidate(); NativeMethods.Check(_webView!.Navigate(destination.AbsoluteUri)); });
    public ValueTask EvaluateDocumentAsync(string documentNonce, string script)
    {
        if (documentNonce.Length != 48 || documentNonce.Any(c => !char.IsAsciiHexDigit(c))) throw new ArgumentException("Invalid document nonce.", nameof(documentNonce));
        return OnUi(() => NativeMethods.Check(_webView!.ExecuteScript($"if(this.__NETWIV_DOCUMENT_NONCE__ === '{documentNonce}'){{{script}\n}}", null)));
    }
    public ValueTask EvaluateDocumentAsync(GuardedDocumentScript script) => EvaluateGuardedDocumentAsync(script, this);
    private ValueTask EvaluateGuardedDocumentAsync(GuardedDocumentScript script, IWebViewHost target)
    {
        script.ValidateTarget(target);
        if (!_backend.Dispatcher.CheckAccess()) return OnUi(() => NativeMethods.Check(_webView!.ExecuteScript(script.Script, null)));
        ThrowIfClosed();
        NativeMethods.Check(_webView!.ExecuteScript(script.Script, null));
        return ValueTask.CompletedTask;
    }
    public async ValueTask EvaluateAsync(string script)
    {
        if (!_backend.Dispatcher.CheckAccess())
        {
            ValueTask operation = await _backend.Dispatcher.InvokeAsync(() => EvaluateAsync(script)).ConfigureAwait(false);
            await operation.ConfigureAwait(false);
            return;
        }
        string? nonce = _activatedNonce;
        long sequence = _sequence;
        await OnUi(() =>
        {
            if (nonce is null || sequence != _sequence || nonce != _activatedNonce) return;
            // ExecuteScript can execute in a replacement document after returning to this pump.
            NativeMethods.Check(_webView!.ExecuteScript($"if(this.__NETWIV_DOCUMENT_NONCE__ === '{nonce}'){{{script}\n}}", null));
        }).ConfigureAwait(false);
    }
    public async ValueTask CloseAsync()
    {
        await _backend.Dispatcher.InvokeAsync(() => { Destroy(); return true; }).ConfigureAwait(false);
        await _nativeClosed.Task.ConfigureAwait(false);
    }
    private async ValueTask OnUi(Action operation) { await _backend.Dispatcher.InvokeAsync(() => { ThrowIfClosed(); operation(); return true; }).ConfigureAwait(false); }
    private void ThrowIfClosed() { if (_closed || _backend.IsStopping) throw new ObjectDisposedException(nameof(WindowsWindow)); }

    private void Resize()
    {
        if (_controller is null || Handle == 0) return;
        NativeMethods.Check(NativeMethods.GetClientRect(Handle, out Rect bounds));
        NativeMethods.Check(_controller.SetBounds(bounds));
        NativeMethods.Check(_controller.NotifyParentWindowPositionChanged());
    }

    internal void Destroy()
    {
        using var execution = UiExecutionContext.Suppress();
        if (_closed) return;
        _closed = true;
        Exception? cursorFailure = null;
        try { ReleaseCursorClip(); } catch (Exception error) { cursorFailure = error; }
        Invalidate();
        _ = CancelResourceHandlersAsync(_lifetime);
        // Destroying the parent during CreateCoreWebView2Controller can suppress its
        // completion callback. Keep the HWND and browser owners until creation unwinds.
        CompleteDestroy();
        if (cursorFailure is not null) _backend.Fail(cursorFailure);
    }

    private void DestroyNativeResources()
    {
        using var execution = UiExecutionContext.Suppress();
        if (_nativeInputDepth != 0) return;
        if (_nativeDestroyed) return;
        _nativeDestroyed = true;
        Exception? failure = null;
        void Cleanup(Action operation) { try { operation(); } catch (Exception error) { failure ??= error; } }
        if (_webView is { } view)
        {
            Cleanup(() => NativeMethods.Check(view.Stop()));
            if (_messageToken.Value != 0) Cleanup(() => NativeMethods.Check(view.RemoveWebMessageReceived(_messageToken)));
            if (_resourceToken.Value != 0) { Cleanup(() => NativeMethods.Check(view.RemoveWebResourceRequested(_resourceToken))); Cleanup(() => NativeMethods.Check(view.RemoveWebResourceRequestedFilter("*", WebResourceContext.All))); }
            if (_navigationToken.Value != 0) Cleanup(() => NativeMethods.Check(view.RemoveNavigationStarting(_navigationToken)));
            if (_contentToken.Value != 0) Cleanup(() => NativeMethods.Check(view.RemoveContentLoading(_contentToken)));
            if (_navigationCompletedToken.Value != 0) Cleanup(() => NativeMethods.Check(view.RemoveNavigationCompleted(_navigationCompletedToken)));
            if (_processToken.Value != 0) Cleanup(() => NativeMethods.Check(view.RemoveProcessFailed(_processToken)));
            if (_newWindowToken.Value != 0) Cleanup(() => NativeMethods.Check(view.RemoveNewWindowRequested(_newWindowToken)));
        }
        foreach (PendingResource resource in _resources.Values)
        {
            Cleanup(() => Respond(resource.Args, new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty)));
            Cleanup(() => NativeMethods.Check(resource.Deferral.Complete()));
            Cleanup(() => Release(resource.Deferral));
            Cleanup(() => Release(resource.Args));
        }
        _resources.Clear();
        DetachInput(Cleanup);
        DetachComposition(Cleanup);
        if (_controller is { } controller) Cleanup(() => NativeMethods.Check(controller.Close()));
        Cleanup(() => Release(_profile)); _profile = null; _browsingProfile = null;
        Cleanup(() => Release(_webView)); Cleanup(() => Release(_controller));
        Cleanup(ReleaseComposition);
        // Explicit profiles can share a browser process with other hosts. Release our
        // environment now; only backend-owned temporary profiles wait for process exit.
        if (_browserEnvironment is null) Cleanup(() => Release(_environment));
        _webView = null; _controller = null;
        _gotFocusHandler = null; _lostFocusHandler = null;
        if (_browserEnvironment is null) _environment = null;
        if (_browserEnvironment is null) ReleaseProfileReservation();
        _messageHandler = null; _resourceHandler = null; _navigationHandler = null; _contentHandler = null; _navigationCompletedHandler = null; _processHandler = null; _newWindowHandler = null;
        Cleanup(ReleaseOwnedCursor);
        if (Handle != 0) Cleanup(() => NativeMethods.Check(NativeMethods.DestroyWindow(Handle)));
        Cleanup(_callbacks.Closed);
        _parent?._children.Remove(this);
        _owner?._ownedWindows.Remove(this);
        _backend.WindowClosed(this);
        RetireProfile();
        _nativeClosed.TrySetResult();
        if (failure is not null) _backend.Fail(failure);
    }

    private int Guard(Action operation, object? release = null)
    {
        using var execution = UiExecutionContext.Suppress();
        try { operation(); return 0; }
        catch (Exception error) { _backend.Fail(error); return 0; }
        finally { try { Release(release); } catch (Exception error) { _backend.Fail(error); } }
    }

    private static void Release(object? value) => ComOwnership.Release(value);
    private async Task CancelResourceHandlersAsync(CancellationTokenSource source)
    {
        try { await source.CancelAsync().ConfigureAwait(false); }
        catch (Exception error) { _backend.Fail(error); }
        finally { source.Dispose(); }
    }
    private void RetireProfile()
    {
        if (_ephemeralProfile is not { } path) return;
        _ephemeralProfile = null;
        _backend.RetireProfile(path, ReleaseBrowserAsync());
    }

    private async Task<bool> ReleaseBrowserAsync()
    {
        if (_browserEnvironment is null) return !_controllerStarted;
        bool exited = !_controllerStarted;
        try
        {
            if (_controllerStarted)
            {
                // BrowserProcessExited has no latency guarantee. A delayed browser must
                // not keep an otherwise closed desktop session alive indefinitely.
                try { await _browserExited.Task.WaitAsync(TimeSpan.FromSeconds(5)); exited = true; }
                catch (TimeoutException) { }
            }
            return exited;
        }
        finally
        {
            try { NativeMethods.Check(_browserEnvironment.RemoveBrowserProcessExited(_browserExitedToken)); }
            finally
            {
                _browserExitedHandler = null;
                Release(_environment);
                _environment = null;
                _browserEnvironment = null;
                ReleaseProfileReservation();
            }
        }
    }

    // ReserveProfile has already checked policy compatibility. Only borrow from a live
    // controller on this STA, never across backends or for an ephemeral profile. The COM
    // getter returns an independent reference, so either window can close first.
    private ICoreWebView2Environment? AcquireProfileEnvironment()
    {
        if (_reservedProfile is null || _environmentOptions is not null) return null;
        var windows = _backend.WindowsOnUiThread;
        for (int i = 0; i < windows.Count; i++)
        {
            var owner = windows[i];
            if (!owner._creationCompleted || owner._closed || owner._reservedProfile != _reservedProfile ||
                owner._webView is not IWebView13 view) continue;
            if (view.GetEnvironment(out var environment) >= 0 && environment is not null) return environment;
        }
        return null;
    }

    private string ResolveProfile()
    {
        BrowserContextOptions? context = _webOptions.Context;
        if (context is not null && _webOptions.ProfileDirectory is not null) throw new ArgumentException("Use either Context or ProfileDirectory.");
        string? language = context?.Language;
        if (language is not null)
        {
            language = System.Globalization.CultureInfo.GetCultureInfo(language).Name;
        }
        string arguments = BrowserArguments(context);
        string optionsKey = (language ?? "") + '\0' + arguments + '\0' + (context?.GeneralAutofillEnabled switch
        { true => "autofill:on", false => "autofill:off", null => "autofill:unchanged" });
        bool extensions = context?.BrowserExtensionsEnabled == true, fluent = context?.FluentScrollbars == true;
        if (extensions || fluent) optionsKey += $"\0extensions:{extensions}\0fluent:{fluent}";
        if (language is not null || arguments.Length != 0 || extensions || fluent)
            _environmentOptions = new EnvironmentOptions(language, arguments.Length == 0 ? null : arguments, extensions, fluent);
        if (context is { Ephemeral: false })
        {
            if (string.IsNullOrWhiteSpace(context.Directory)) throw new ArgumentException("A persistent browser context requires a directory.");
            if (string.IsNullOrWhiteSpace(context.ProfileId) || context.ProfileId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_')) throw new ArgumentException("Profile IDs contain only ASCII letters, digits, hyphens and underscores.");
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(context.Directory, context.ProfileId)));
            _profilePolicyGate = _backend.ReserveProfile(directory, optionsKey);
            return _reservedProfile = directory;
        }
        if (context is { Directory: not null }) throw new ArgumentException("An ephemeral browser context cannot specify a persistent directory.");
        if (_webOptions.ProfileDirectory is { } explicitDirectory)
        {
            string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(explicitDirectory));
            _profilePolicyGate = _backend.ReserveProfile(directory, optionsKey);
            return _reservedProfile = directory;
        }
        return _ephemeralProfile = Path.Combine(Path.GetTempPath(), "netwiv-profile-" + Guid.NewGuid().ToString("N"));
    }

    private void ReleaseProfileReservation()
    {
        if (_reservedProfile is { } profile) { _reservedProfile = null; _backend.ReleaseProfile(profile); }
        _profilePolicyGate = null;
        _environmentOptions = null;
    }

    private static string BrowserArguments(BrowserContextOptions? context)
    {
        if (context?.Proxy is null && context?.AdditionalBrowserArguments is not { Count: > 0 }) return "";
        var arguments = new List<string>(context?.AdditionalBrowserArguments ?? Array.Empty<string>());
        if (context?.Proxy is { } proxy)
        {
            if (!proxy.IsAbsoluteUri || proxy.Scheme is not ("http" or "https" or "socks4" or "socks5")
                || proxy.UserInfo.Length != 0 || proxy.Query.Length != 0 || proxy.Fragment.Length != 0 || proxy.AbsolutePath is not ("" or "/"))
                throw new ArgumentException("A proxy must be an HTTP, HTTPS, SOCKS4 or SOCKS5 server URI without credentials or a path.");
            if (arguments.Any(argument => argument is not null && (argument.StartsWith("--proxy-", StringComparison.OrdinalIgnoreCase) || argument.Equals("--no-proxy-server", StringComparison.OrdinalIgnoreCase))))
                throw new ArgumentException("Proxy options cannot also appear in additional browser arguments.");
            arguments.Add("--proxy-server=" + proxy.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));
        }
        var result = new StringBuilder();
        foreach (string argument in arguments)
        {
            if (string.IsNullOrWhiteSpace(argument) || argument.Contains('\0') || argument.Contains('\r') || argument.Contains('\n')) throw new ArgumentException("Browser argument tokens cannot be empty or contain control separators.");
            if (result.Length != 0) result.Append(' ');
            // Windows command-line quoting: preserve each caller-provided token exactly,
            // including embedded quotes and backslashes. No shell is involved.
            result.Append('"');
            int slashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\') { slashes++; continue; }
                result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
                result.Append(character);
                slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('"');
        }
        if (result.Length > 16000) throw new ArgumentException("Browser arguments exceed the Windows command-line budget.");
        return result.ToString();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    internal static nint WindowProcedure(nint window, uint message, nuint wParam, nint lParam)
    {
        using var execution = UiExecutionContext.Suppress();
        if (Windows.TryGetValue(window, out WindowsWindow? host))
        {
            try
            {
                if (message == 0x0021 && !host.FocusOwner.FocusableNative) return 3; // MA_NOACTIVATE
                if (message == 0x0083 && lParam != 0 && host.OverlayHeight > 0) return host.OverlayClientArea(wParam, lParam);
                if (host.CompositionMessage(message, wParam, lParam, out nint compositionResult)) return compositionResult;
                if (message == 0x0005)
                {
                    host.Resize(); host.ObserveStateChange();
                    host.UpdateControllerVisibility(wParam != 1 && NativeMethods.IsWindowVisible(window));
                }
                if (message == 0x0003) host.NotifyPositionChanged();
                if (message is 0x0003 or 0x0005 && ReferenceEquals(CursorClipOwner, host) && host._cursorGrab != CursorGrabMode.None) host.ApplyCursorClip(host._cursorGrab);
                if (message is 0x0003 or 0x0005) host.QueueWindowEvent(WindowEventKind.GeometryChanged);
                if (message == 0x0018) { host.UpdateControllerVisibility(wParam != 0); host.QueueWindowEvent(WindowEventKind.VisibilityChanged); }
                if (message == 0x0006)
                {
                    if ((wParam & 0xffff) == 0) host.ReleaseCursorClip();
                    host.QueueWindowEvent(WindowEventKind.FocusChanged);
                }
                if (message == 0x0020 && (lParam.ToInt64() & 0xffff) == 1 && host.ApplyConfiguredCursor()) return 1;
                if (message == 0x0084 && !host._hitTestVisible) return -1;
                if (message == 0x0024) { host.ApplySizeConstraints(lParam); return 0; }
                if (message == 0x0010)
                {
                    if (host._callbacks.CloseRequested is { } requested) requested();
                    else host._backend.Dispatcher.PostSystem(host.Destroy);
                    return 0;
                }
                if (message == 0x02E0)
                {
                    Rect suggested = Marshal.PtrToStructure<Rect>(lParam);
                    NativeMethods.Check(NativeMethods.SetWindowPos(window, 0, suggested.Left, suggested.Top, suggested.Right - suggested.Left, suggested.Bottom - suggested.Top, 0x0014));
                    host.RefreshCursorForDpi((uint)(wParam & 0xffff));
                    host.QueueWindowEvent(WindowEventKind.ScaleChanged);
                    foreach (WindowsWindow child in host._children.ToArray()) if (!child._closed) child.LayoutChild(child._childBounds);
                }
                if (message == 0x0082) { Windows.TryRemove(window, out _); host.Handle = 0; }
            }
            catch (Exception error) { host._backend.Fail(error); return 0; }
        }
        return NativeMethods.DefWindowProc(window, message, wParam, lParam);
    }

    private sealed record PendingResource(ICoreWebView2WebResourceRequestedEventArgs Args, IWebViewDeferral Deferral);
}
