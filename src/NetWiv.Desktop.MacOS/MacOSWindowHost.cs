using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace NetWiv.Desktop.MacOS;

internal sealed partial class MacOSWindowHost : IWindowHost, IWebViewHost, INativeWindowHandle,
    IWindowFeaturesHost, IWebViewFeaturesHost, IChildWebViewFactory, IGuardedBinaryDocumentHost, IJsonDocumentHost
{
    private void ApplyBrowserPolicies(WebViewOptions options)
    {
        if (options.DevTools && !OperatingSystem.IsMacOSVersionAtLeast(13, 3))
            throw new PlatformNotSupportedException("Safari inspection of WKWebView requires macOS 13.3 or later.");
        if (AppleNative.WebViewPolicies(_native, options.JavaScriptEnabled == false ? 0 : 1,
            options.ZoomHotkeysEnabled is bool zoom ? (zoom ? 1 : 0) : -1, options.DevTools ? 1 : 0) == 0)
            throw new InvalidOperationException("WKWebView rejected the requested browser policies.");
    }

    private const string HandshakePrefix = "__netwiv_document:";
    private const int MaximumBodyBytes = 16 * 1024 * 1024;
    private const int MaximumPendingResources = 256;
    private const string InitialScript = NativeBinaryBootstrap.Script + """
        (root=>{
          const bytes=root.crypto.getRandomValues(new Uint8Array(16));
          const nonce=Array.from(bytes,b=>b.toString(16).padStart(2,'0')).join('');
          Object.defineProperty(root,'__NETWIV_DOCUMENT_NONCE__',{value:nonce});
          Object.defineProperty(root,'__NETWIV_DOCUMENT_ORIGIN__',{value:root.origin});
          Object.defineProperty(root,'__NETWIV_NATIVE_POST__',{
            value:json=>root.webkit.messageHandlers.netwiv.postMessage(json)});
          root.webkit.messageHandlers.netwiv.postMessage('__netwiv_document:'+nonce);
          root.addEventListener('pageshow',event=>{if(event.persisted)
            root.webkit.messageHandlers.netwiv.postMessage('__netwiv_document:'+nonce);});
        })(this);
        """;
    private readonly MacOSDesktopBackend _backend;
    private readonly WebViewOptions _options;
    private readonly WebViewCallbacks _callbacks;
    private readonly string binaryBootstrapChallenge = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private string BuildInitialScript() => InitialScript.Replace("__NETWIV_BINARY_CHALLENGE__", binaryBootstrapChallenge, StringComparison.Ordinal);
    private readonly MacBrowserContext browserContext;
    private readonly Dictionary<nint, PendingResource> _requests = [];
    private readonly Dictionary<ulong, (string Nonce, ulong Generation)> _handshakes = [];
    private GCHandle _root;
    private nint _native;
    private Uri? _committed;
    private string? _nonce;
    private ulong _documentGeneration;
    private ulong _taskGeneration;
    private ulong _handshakeSequence;
    internal int PendingResourceCount => _requests.Count;
    internal bool HasCallbackRoot => _root.IsAllocated;
    internal int StoppedResourceCount { get; private set; }

    internal unsafe MacOSWindowHost(MacOSDesktopBackend backend, WindowOptions window,
        WebViewOptions options, WebViewCallbacks callbacks)
    {
        if (window.ExcludeFromCapture) throw new NotSupportedException("Capture exclusion requires Windows.");
        _backend = backend;
        _options = options;
        _callbacks = callbacks;
        browserContext = backend.AcquireContext(options);
        try
        {
            _root = GCHandle.Alloc(this);
            _native = AppleNative.WindowCreate(window.Title, window.Width, window.Height,
                0, BuildInitialScript(), browserContext.Native, &NativeCallback, GCHandle.ToIntPtr(_root));
            if (_native == 0) throw new InvalidOperationException("AppKit window creation failed.");
            ApplyInitialOptionsOnUi(window);
            ApplyBrowserPolicies(options);
            if (options.ExternalDrop != ExternalDropMode.Browser && AppleNative.WebViewDropMode(_native, (int)options.ExternalDrop) == 0)
                throw new InvalidOperationException("WKWebView rejected the external drop mode.");
            ApplyInitialAppearanceOnUi();
        }
        catch { AbortCreation(); throw; }
    }

    public IWebViewHost WebView => this;
    public nint Handle => _native == 0 ? 0 : AppleNative.WindowHandle(_native);
    public string Platform => "macos";

    internal void NavigateInitial() => NavigateOnUi(_options.Source ?? new Uri(new Uri("netwiv://app/"), _options.LocalPath));
    public ValueTask SetTitleAsync(string title) => Mutate(() => AppleNative.WindowTitle(_native, title));
    public ValueTask SetBoundsAsync(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        return Mutate(() => AppleNative.WindowBounds(_native, width, height));
    }
    public ValueTask ShowAsync() => Mutate(() => AppleNative.WindowShow(_native));
    public ValueTask FocusAsync() => EnterFocusAsync(activateParent: true, bestEffort: false);
    public ValueTask CloseAsync() => new(_backend.Dispatcher.InvokeAsync(() => { CloseOnUi(); return true; }).AsTask());
    public ValueTask NavigateAsync(Uri destination) => new(_backend.Dispatcher.InvokeAsync(() =>
    {
        NavigateOnUi(destination);
        return true;
    }).AsTask());
    public ValueTask EvaluateAsync(string script)
    {
        // Capture before queuing. A completion queued for an old document must
        // never acquire a replacement document's nonce on the next UI turn.
        var targetNonce = _nonce;
        return Mutate(() => targetNonce is null ? 1 :
            AppleNative.WindowEvaluate(_native, Guard(script, targetNonce)));
    }

    public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script)
    {
        if (!Guid.TryParseExact(expectedDocumentNonce, "N", out _))
            throw new ArgumentException("A document-start nonce is required.", nameof(expectedDocumentNonce));
        return Mutate(() => AppleNative.WindowEvaluate(_native, Guard(script, expectedDocumentNonce)));
    }

    public ValueTask EvaluateDocumentAsync(GuardedDocumentScript script) => EvaluateGuardedDocumentAsync(script, this);
    internal ValueTask EvaluateGuardedDocumentAsync(GuardedDocumentScript script, IWebViewHost expectedTarget)
    {
        ArgumentNullException.ThrowIfNull(script);
        script.ValidateTarget(expectedTarget);
        if (!Guid.TryParseExact(script.DocumentNonce, "N", out _))
            throw new ArgumentException("A document-start nonce is required.", nameof(script));
        return Mutate(() => AppleNative.WindowEvaluate(_native, script.Script));
    }

    private ValueTask Mutate(Func<int> mutation) => new(_backend.Dispatcher.InvokeAsync(() =>
    {
        EnsureOpen();
        if (mutation() == 0) throw new InvalidOperationException("The AppKit operation failed.");
        return true;
    }).AsTask());

    private void NavigateOnUi(Uri uri)
    {
        EnsureOpen();
        if (!uri.IsAbsoluteUri) throw new ArgumentException("Navigation requires an absolute URI.", nameof(uri));
        if (AppleNative.WindowNavigate(_native, uri.AbsoluteUri) == 0)
            throw new InvalidOperationException("WKWebView navigation failed.");
    }

    private void EnsureOpen() => ObjectDisposedException.ThrowIf(_native == 0, this);
    private static string Guard(string script, string nonce) =>
        "if(this.__NETWIV_DOCUMENT_NONCE__==='" + nonce + "'){" + script + "\n}";

    internal void CloseOnUi()
    {
        if (_native == 0) return;
        focusTransition.Fail(new ObjectDisposedException(nameof(MacOSWindowHost)));
        _nonce = null;
        _handshakes.Clear();
        _documentGeneration++;
        refreshCompletion?.TrySetException(new ObjectDisposedException(nameof(MacOSWindowHost)));
        refreshCompletion = null;
        stateTransition.Fail(new ObjectDisposedException(nameof(MacOSWindowHost)));
        foreach (var clear in dataClears.Values) clear.TrySetException(new ObjectDisposedException(nameof(MacOSWindowHost)));
        dataClears.Clear();
        foreach (var child in children.ToArray()) child.CloseOnUi();
        foreach (var owned in ownedWindows.ToArray()) owned.CloseOnUi();
        ownerWindow?.ownedWindows.Remove(this);
        if (ReferenceEquals(_backend.CursorLockOwner, this)) _backend.CursorLockOwner = null;
        try { _callbacks.InvalidateDocument(); }
        finally
        {
            ClearBinaryOnUi();
            binaryAdmission.Close();
            // Finish only live tasks. stopURLSchemeTask can reenter each native call.
            foreach (var pending in _requests.Values.ToArray())
            {
                if (IsRegistered(pending)) AppleNative.TaskFail(pending.Pointer);
                StopTaskOnUi(pending.Pointer, pending.Generation);
            }
            var native = _native;
            _native = 0;
            var released = AppleNative.WindowRelease(native);
            _backend.ReleaseContext(browserContext);
            _root.Free();
            _backend.Remove(this);
            if (childOwner is { } ownedChild) ownedChild.CurrentParent.RemoveChild(ownedChild);
            _callbacks.Closed();
            if (released == 0) throw new InvalidOperationException("WKWebView teardown failed.");
        }
    }

    private void OnCommit(string value)
    {
        if (_native == 0 || !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return;
        _nonce = null;
        refreshCompletion?.TrySetException(new OperationCanceledException("The child document navigated during reactivation."));
        refreshCompletion = null;
        _handshakes.Clear();
        _committed = uri;
        _documentGeneration++;
        _callbacks.InvalidateDocument();
        ClearBinaryOnUi();
        // WebKit owns each task's document association and reports retired tasks
        // through stopURLSchemeTask. A request started before this callback may
        // be this navigation's own main resource; callback timing is not identity.
    }

    private void OnMessage(string json, Uri? source, bool mainFrame)
    {
        if (_native == 0 || _backend.IsStopping) return;
        if (json.StartsWith(HandshakePrefix, StringComparison.Ordinal))
        {
            var nonce = json[HandshakePrefix.Length..];
            if (!mainFrame || source is null || _committed != source ||
                !Guid.TryParseExact(nonce, "N", out _)) return;
            if (_nonce == nonce || _handshakes.Count >= 32 ||
                _handshakes.Values.Any(candidate => candidate.Nonce == nonce && candidate.Generation == _documentGeneration)) return;
            var request = ++_handshakeSequence;
            _handshakes.Add(request, (nonce, _documentGeneration));
            if (AppleNative.WindowEvaluateBoolean(_native,
                MacDocumentIdentity.Check(_committed, nonce), request) == 0)
                throw new InvalidOperationException("WKWebView document identity check failed.");
            return;
        }
        _callbacks.MessageReceived(new NativeWebMessage(json, source,
            mainFrame ? NativeFrameKind.MainFrame : NativeFrameKind.Subframe));
    }

    private void OnNavigationFailed(bool provisional, ulong navigation)
    {
        // Provisional navigation never retired this committed DOM's authority.
        // Its failure likewise cannot retire the still-authenticated document;
        // an actual replacement commit, crash or close performs revocation.
        if (provisional && _nonce is not null) return;
        _nonce = null;
        _handshakes.Clear();
        _documentGeneration++;
        _callbacks.InvalidateDocument();
        ClearBinaryOnUi();
        var generation = _documentGeneration;
        _backend.Dispatcher.PostSystem(() =>
        {
            if (_native == 0 || generation != _documentGeneration || _backend.IsStopping ||
                AppleNative.WindowNavigationGeneration(_native) != navigation) return;
            CloseOnUi();
        });
    }

    private void OnBooleanResult(ulong request, bool matches)
    {
        if (!_handshakes.Remove(request, out var candidate) || _native == 0 || candidate.Generation != _documentGeneration) return;
        if (candidate.Generation == unchecked((ulong)Volatile.Read(ref abandonedRefreshGeneration))) return;
        if (_backend.IsStopping || !matches || _committed is null)
        {
            refreshCompletion?.TrySetException(new OperationCanceledException("The WK document is no longer available for reactivation."));
            refreshCompletion = null;
            return;
        }
        var nonce = candidate.Nonce;
        if (_nonce == nonce) return;
        var activation = _callbacks.CommitDocument(_committed, nonce, DocumentTransportFeatures.BinaryReplies);
        if (activation.IsDeferred)
        {
            reparentNonce = nonce;
            return;
        }
        _nonce = nonce;
        ActivateBinaryOnUi(activation, nonce);
        if (AppleNative.WindowEvaluate(_native, Guard(activation.BootstrapScript, nonce)) == 0)
            throw new InvalidOperationException("WKWebView bootstrap evaluation failed.");
        reparentNonce = null;
        refreshCompletion?.TrySetResult();
        refreshCompletion = null;
    }

    private unsafe void StartTaskOnUi(nint pointer, string uri)
    {
        if (_requests.Count >= MaximumPendingResources)
        {
            AppleNative.TaskFail(pointer);
            return;
        }
        // Retain synchronously before returning to WebKit. A stopped task pointer
        // may be reused, so async completions also compare the unique request owner.
        AppleNative.ObjectRetain(pointer);
        var method = Copy(AppleNative.TaskMethod(pointer));
        var pending = new PendingResource(pointer, ++_taskGeneration, method);
        if (!_requests.TryAdd(pointer, pending))
        {
            AppleNative.ObjectRelease(pointer);
            throw new InvalidOperationException("WebKit reused an active scheme task.");
        }
        try
        {
            var bytes = AppleNative.TaskBody(pointer, out var length, out var hasStream);
            if (hasStream != 0 || length > MaximumBodyBytes)
                pending.Body = new MacRequestStream(AppleNative.TaskBodyStream(pointer));
            var body = pending.Body is null ? new ReadOnlySpan<byte>((void*)bytes, checked((int)length)).ToArray() : [];
            var headers = AppleNative.TaskHeaders(pointer);
            IReadOnlyList<KeyValuePair<string, string>> headerValues;
            try { headerValues = ParseHeaders(Copy(headers)); }
            finally { AppleNative.StringFree(headers); }
            var request = new ResourceRequest(new Uri(uri), method,
                headerValues, body) { BodyStream = pending.Body };
            _backend.Dispatcher.PostSystem(() => { if (IsRegistered(pending)) _ = RespondAsync(pending, request); });
        }
        catch
        {
            FailTaskOnUi(pending);
            throw;
        }
    }

    private async Task RespondAsync(PendingResource pending, ResourceRequest request)
    {
        using var execution = UiExecutionContext.Suppress();
        var token = pending.Cancellation.Token;
        try
        {
            ResourceResponse response;
            using (pending.Body)
            {
                if (pending.Body is not null) await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                token.ThrowIfCancellationRequested();
                response = _options.ResourceHandler is null
                    ? new ResourceResponse(404, "text/plain", ReadOnlyMemory<byte>.Empty)
                    : await _options.ResourceHandler(request, token).ConfigureAwait(false);
            }
            await using var stream = response.BodyStream;
            bool head = string.Equals(pending.Method, "HEAD", StringComparison.OrdinalIgnoreCase);
            var headers = EncodeHeaders(response, response.RepresentationLength(head));
            if (!await _backend.Dispatcher.InvokeSystemAsync(() =>
                IsRegistered(pending) && AppleNative.TaskResponse(pending.Pointer, response.Status, response.ContentType, headers) != 0,
                token).ConfigureAwait(false)) throw new IOException("Failed to send WKWebView response headers.");
            if (!head)
            {
                if (stream is not null)
                {
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    await response.CopyStreamAsync(SendAsync, token).ConfigureAwait(false);
                }
                else
                {
                    var remaining = response.Body;
                    while (!remaining.IsEmpty)
                    {
                        int size = Math.Min(64 * 1024, remaining.Length);
                        await SendAsync(remaining[..size], token).ConfigureAwait(false);
                        remaining = remaining[size..];
                    }
                }
            }
            _backend.Dispatcher.PostSystem(() =>
            {
                if (!IsRegistered(pending)) return;
                AppleNative.TaskFinish(pending.Pointer);
                StopTaskOnUi(pending.Pointer, pending.Generation);
            });
        }
        catch
        {
            try { _backend.Dispatcher.PostSystem(() => FailTaskOnUi(pending)); }
            catch (InvalidOperationException error) { if (!_backend.IsStopping) _backend.CallbackFailed(error); }
        }

        async ValueTask SendAsync(ReadOnlyMemory<byte> chunk, CancellationToken cancellation)
        {
            if (!await _backend.Dispatcher.InvokeSystemAsync(() => SendDataOnUi(pending, chunk), cancellation).ConfigureAwait(false))
                throw new IOException("WKWebView stopped reading the resource.");
        }
    }

    private unsafe bool SendDataOnUi(PendingResource pending, ReadOnlyMemory<byte> chunk)
    {
        if (!IsRegistered(pending)) return false;
        fixed (byte* bytes = chunk.Span)
            return AppleNative.TaskData(pending.Pointer, bytes, (nuint)chunk.Length) != 0;
    }

    private bool IsRegistered(PendingResource pending) => _native != 0 &&
        _requests.TryGetValue(pending.Pointer, out var current) && current.Generation == pending.Generation;

    private void FailTaskOnUi(PendingResource pending)
    {
        if (!IsRegistered(pending)) return;
        AppleNative.TaskFail(pending.Pointer);
        StopTaskOnUi(pending.Pointer, pending.Generation);
    }

    private void StopTaskOnUi(nint pointer, ulong? expectedGeneration = null)
    {
        if (!_requests.TryGetValue(pointer, out var pending) ||
            expectedGeneration is { } generation && pending.Generation != generation) return;
        _requests.Remove(pointer);
        pending.Body?.Dispose();
        _ = CancelAsync(pending.Cancellation);
        AppleNative.ObjectRelease(pointer);
    }

    private static async Task CancelAsync(CancellationTokenSource cancellation)
    {
        try { await cancellation.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* User cancellation callbacks run outside the native frame. */ }
        finally { cancellation.Dispose(); }
    }

    private static string Copy(nint value) => Marshal.PtrToStringUTF8(value) ?? "";

    private unsafe Uri? MessageSource(nint value)
    {
        if (value == 0) return null;
        var bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)value);
        if (_committed is { } committed && Ascii.Equals(bytes, committed.OriginalString.AsSpan())) return committed;
        return Uri.TryCreate(Encoding.UTF8.GetString(bytes), UriKind.Absolute, out var uri) ? uri : null;
    }

    private unsafe bool TryQueueBorrowed(nint value, Uri? source, bool mainFrame)
    {
        if (value == 0 || source is null || _callbacks.BorrowedMessageReceived is null) return false;
        var bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)value);
        if (bytes.Length is < 32 * 1024 or > EndpointRegistry.DefaultRequestBytes) return false;
        var buffer = ArrayPool<char>.Shared.Rent(bytes.Length);
        int count;
        try { count = Encoding.UTF8.GetChars(bytes, buffer); }
        catch { ArrayPool<char>.Shared.Return(buffer, clearArray: true); throw; }
        _ = QueueBorrowedAsync(buffer, count, source, mainFrame, _documentGeneration);
        return true;
    }

    private async Task QueueBorrowedAsync(char[] buffer, int count, Uri source, bool mainFrame, ulong generation)
    {
        var started = false;
        try
        {
            // Return to the renting UI thread. InvokeAsync also reports work rejected before execution.
            await _backend.Dispatcher.InvokeAsync(() =>
            {
                started = true;
                try
                {
                    if (_native != 0 && !_backend.IsStopping && generation == _documentGeneration)
                        _callbacks.BorrowedMessageReceived!(buffer.AsMemory(0, count), source,
                            mainFrame ? NativeFrameKind.MainFrame : NativeFrameKind.Subframe, null);
                    return true;
                }
                finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
            }).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (!started && _backend.IsStopping) { }
        catch (Exception error) { _backend.CallbackFailed(error); }
        finally { if (!started) ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
    }

    private static IReadOnlyList<KeyValuePair<string, string>> ParseHeaders(string value) =>
        value.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var split = line.IndexOf('\t');
            return new KeyValuePair<string, string>(line[..split], line[(split + 1)..]);
        }).ToArray();

    private static string EncodeHeaders(ResourceResponse response, long length)
    {
        if (response.Status is < 100 or > 599 || string.IsNullOrWhiteSpace(response.ContentType) ||
            response.ContentType.Any(character => character < ' ' || character == 127))
            throw new ArgumentException("The resource response requires a valid status and content type.", nameof(response));
        // NSHTTPURLResponse accepts a dictionary. Reject repeated names rather than
        // silently dropping ordered multi-value response headers.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Content-Type" };
        var lines = new List<string>();
        foreach (var (name, value) in response.Headers ?? [])
        {
            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (string.IsNullOrEmpty(name) || !names.Add(name) ||
                name.Any(character => character <= ' ' || character >= 127 || "()<>@,;:\\\"/[]?={}".Contains(character)) ||
                value.Any(character => character < ' ' || character == 127))
                throw new NotSupportedException("WK response headers require unique token names and single-line values.");
            lines.Add(name + "\t" + value + "\n");
        }
        lines.Add("Content-Length\t" + length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
        return string.Concat(lines);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativeCallback(nint context, int kind, nint value, nint source, int mainFrame, nint task)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = (MacOSWindowHost)GCHandle.FromIntPtr(context).Target!;
        try
        {
            var messageSource = kind == 2 ? host.MessageSource(source) : null;
            if (kind == 2 && (host._native == 0 || host._backend.IsStopping ||
                host.TryQueueBorrowed(value, messageSource, mainFrame != 0))) return;
            var text = Copy(value);
            // WebKit may synchronously stop a task from didReceiveResponse/Data.
            // Invalidate before returning, so the next progress call is suppressed.
            if (kind == 5)
            {
                host.StoppedResourceCount++;
                host.StopTaskOnUi(task);
                return;
            }
            if (host._native == 0) return;
            if (kind == 14)
            {
                if (host._backend.IsStopping) return;
                using var payload = System.Text.Json.JsonDocument.Parse(text);
                var point = payload.RootElement;
                var paths = point[4].EnumerateArray().Select(entry => entry.GetString()!).ToArray();
                host._callbacks.FileDrag?.Invoke(new((FileDragKind)mainFrame, new(point[0].GetDouble(), point[1].GetDouble()), paths)
                    { WindowPosition = new(point[2].GetDouble(), point[3].GetDouble()) });
                return;
            }
            if (kind == 12) { host.CompleteBinaryOnUi((ulong)task, mainFrame); return; }
            if (kind == 4)
            {
                if (host._backend.IsStopping) AppleNative.TaskFail(task);
                else host.StartTaskOnUi(task, text);
                return;
            }
            if (kind == 1) { host.OnCommit(text); return; }
            if (kind == 13) { host.OnNavigationFailed(mainFrame != 0, (ulong)task); return; }
            if (kind == 6)
            {
                host._nonce = null;
                host._handshakes.Clear();
                host._documentGeneration++;
                host._callbacks.InvalidateDocument();
                host.ClearBinaryOnUi();
                foreach (var pointer in host._requests.Keys.ToArray()) host.StopTaskOnUi(pointer);
                return;
            }
            var generation = host._documentGeneration;
            Action process = () =>
            {
                if (host._native == 0) return;
                if (kind is 2 or 8 && host._backend.IsStopping) return;
                switch (kind)
                {
                    case 2:
                        if (generation == host._documentGeneration)
                            host.OnMessage(text, messageSource, mainFrame != 0);
                        break;
                    case 3: host.CloseOnUi(); break;
                    case 7: host.OnBooleanResult((ulong)task, mainFrame != 0); break;
                    case 8:
                        if (host._callbacks.CloseRequested is { } closeRequested) closeRequested();
                        else host.CloseOnUi();
                        break;
                    case 9: host.PublishWindowChange((WindowEventKind)mainFrame); break;
                    case 10: host.stateTransition.Fail(new InvalidOperationException("AppKit failed to " + text + " fullscreen.")); break;
                    case 11: host.CompleteDataClear((ulong)task); break;
                }
            };
            if (kind is 2 or 8)
            {
                if (host._backend.IsStopping) return;
                try { host._backend.Dispatcher.Post(process); }
                catch (InvalidOperationException) when (host._backend.IsStopping) { }
            }
            else host._backend.Dispatcher.PostSystem(process);
        }
        catch
        {
            // Never unwind through an Objective-C callback frame.
            try { host._backend.CallbackFailed(); }
            catch { /* Fault reporting cannot unwind through an Objective-C frame. */ }
        }
    }

    private sealed class PendingResource(nint pointer, ulong generation, string method)
    {
        internal nint Pointer { get; } = pointer;
        internal ulong Generation { get; } = generation;
        internal string Method { get; } = method;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal MacRequestStream? Body { get; set; }
    }
}
