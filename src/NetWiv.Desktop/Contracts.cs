namespace NetWiv.Desktop;

/// <summary>Schedules native UI operations on the thread that owns the desktop event loop.</summary>
public interface IUiDispatcher
{
    /// <summary>Reports whether the caller is on the dispatcher thread.</summary>
    bool CheckAccess();
    /// <summary>Queues work without waiting for its result.</summary>
    void Post(Action work);
    /// <summary>Schedules a function and returns its result. The token controls cancellation before admission.</summary>
    ValueTask<T> InvokeAsync<T>(Func<T> work, CancellationToken beforeAdmission = default);
}

/// <summary>Optional native-loop accelerator integration. The subscription is owned by the registering service.</summary>
public interface INativeMessageFilterRegistry
{
    IDisposable Register(Func<nint, uint, nuint, nint, bool> filter);
}
public interface INativeMessageFilterSource
{
    INativeMessageFilterRegistry? NativeMessageFilters { get; }
}

/// <summary>The backend owns the calling thread's native event loop. Run is single-use.</summary>
public interface IDesktopBackend
{
    /// <summary>Whether nondefault initial activation and focusability policies are supported.</summary>
    bool SupportsWindowFocusPolicy => false;
    /// <summary>Whether this backend can reserve a window for asynchronous pointer confinement.</summary>
    bool SupportsCursorConfinement => false;
    void Run(DesktopBackendContext context);
    void RequestStop();
    ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView,
        WebViewCallbacks callbacks, CancellationToken beforeAdmission = default);
}

/// <summary>Initial placement, appearance and interaction policy for a top-level window.</summary>
public sealed record WindowOptions
{
    /// <summary>Unique live window ID. Override the default main ID when opening a second window.</summary>
    public string Id { get; init; } = "main";
    /// <summary>Initial native window title. Change it later with DesktopWindow.SetTitleAsync.</summary>
    public string Title { get; init; } = "NetWiv";
    /// <summary>Requested initial width. Must be positive and defaults to 1000.</summary>
    public int Width { get; init; } = 1000;
    /// <summary>Requested initial height. Must be positive and defaults to 700.</summary>
    public int Height { get; init; } = 700;
    /// <summary>Show the window at creation. A hidden window does not receive initial focus.</summary>
    public bool Visible { get; init; } = true;
    /// <summary>One-time best-effort activation and primary browser entry. Hidden, minimized,
    /// disabled or nonfocusable windows do not acquire focus or defer this request.</summary>
    public bool InitiallyFocused { get; init; } = true;
    /// <summary>Allows native window activation and OS keyboard-focus acquisition. Independent of
    /// Enabled and authorization; changing this does not force blur or suppress mouse interaction.
    /// Does not control DOM activeElement/document.hasFocus or engine logical-focus events.</summary>
    public bool Focusable { get; init; } = true;
    /// <summary>Reserve this window for RequestCursorConfinementAsync. On native Wayland, WebKit
    /// pointer lock is denied for all views of this window. Does not confine the pointer at creation.</summary>
    public bool EnableCursorConfinement { get; init; }
    public PhysicalPoint? Position { get; init; }
    public WindowState State { get; init; } = WindowState.Normal;
    public WindowSizeConstraints? SizeConstraints { get; init; }
    public bool Decorated { get; init; } = true;
    public bool Resizable { get; init; } = true;
    /// <summary>Request WDA_EXCLUDEFROMCAPTURE for this top-level window (Windows 10 2004+). Not DRM.</summary>
    public bool ExcludeFromCapture { get; init; }
    public bool AlwaysOnTop { get; init; }
    public bool Enabled { get; init; } = true;
    public WindowEffect Effect { get; init; } = WindowEffect.None;
    /// <summary>User close deferrals time out with a veto and an observable TimeoutException.</summary>
    public TimeSpan CloseDeferralTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Selects the initial document, browser settings and resource handler for one view.</summary>
public sealed record WebViewOptions
{
    /// <summary>Explicit document URL, for example the loopback development server. Configure its origin permissions separately.</summary>
    public Uri? Source { get; init; }
    /// <summary>Initial bundled page relative to the local origin. Defaults to index.html.</summary>
    public string LocalPath { get; init; } = "index.html";
    /// <summary>Permits developer tools for this view without opening them automatically.
    /// When false, explicit host and guest requests to open developer tools are rejected.</summary>
    public bool DevTools { get; init; }
    /// <summary>Page script policy. Host-injected scripts are separate.</summary>
    public bool? JavaScriptEnabled { get; init; }
    /// <summary>Browser zoom keys (Ctrl on Windows/Linux, Command on macOS) and Windows Ctrl+wheel policy. Null preserves the engine default.
    /// Programmatic zoom remains available. Explicit requests reject on unsupported backends.</summary>
    public bool? ZoomHotkeysEnabled { get; init; }
    public string? ProfileDirectory { get; init; }
    public BrowserContextOptions? Context { get; init; }
    public string? UserAgent { get; init; }
    public RgbaColor? BackgroundColor { get; init; }
    public ExternalDropMode ExternalDrop { get; init; } = ExternalDropMode.Browser;
    /// <summary>Serves local requests. Assign AssetBundle.HandleAsync when using a trusted asset snapshot.</summary>
    public Func<ResourceRequest, CancellationToken, ValueTask<ResourceResponse>>? ResourceHandler { get; init; }
    // A framework handler such as Blazor can wrap its application bundle.
    internal IDevelopmentAssets? DevelopmentAssets { get; init; }
}

public interface IWindowHost
{
    IWebViewHost WebView { get; }
    ValueTask SetTitleAsync(string title);
    ValueTask SetBoundsAsync(int width, int height);
    ValueTask ShowAsync();
    ValueTask FocusAsync();
    ValueTask CloseAsync();
}

public interface IWebViewHost
{
    ValueTask NavigateAsync(Uri destination);
    ValueTask EvaluateAsync(string script);
    /// <summary>Evaluate only when the browser's document-start nonce still equals the captured nonce.
    /// This path must remain available after IPC authority revocation to notify the surviving document.
    /// Guard at actual engine execution; never replace expectedDocumentNonce with a newly current nonce.</summary>
    ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script);
    /// <summary>The default safely supports external backends by retaining their raw-script guard.
    /// Owned backends may execute Script directly only after ValidateTarget and their normal native admission checks.</summary>
    ValueTask EvaluateDocumentAsync(GuardedDocumentScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        script.ValidateTarget(this);
        return EvaluateDocumentAsync(script.DocumentNonce, script.Script);
    }
}

/// <summary>Optional trusted backend handle. Never serialize this to a guest.</summary>
public interface INativeWindowHandle
{
    nint Handle { get; }
    string Platform { get; }
}

public enum NativeFrameKind { Unavailable, MainFrame, Subframe }

/// <summary>Source and frame are captured from the engine, never the guest envelope.</summary>
public sealed record NativeWebMessage(string Json, Uri? Source, NativeFrameKind Frame)
{
    /// <summary>Backing path extracted by the native host from this message's single attached file.</summary>
    public string? BrowserFilePath { get; init; }
}

/// <summary>Callbacks must be called on the UI thread; native callback exceptions must be contained.</summary>
public delegate DocumentActivation DocumentCommitHandler(Uri source, string nonce,
    DocumentTransportFeatures features = DocumentTransportFeatures.None);

public enum DocumentTransportFeatures { None, BinaryReplies }

/// <summary>Callbacks must be called on the UI thread; native callback exceptions must be contained.</summary>
public sealed class WebViewCallbacks
{
    public required DocumentCommitHandler CommitDocument { get; init; }
    public required Action<NativeWebMessage> MessageReceived { get; init; }
    // Preserve native frame identity. Text is valid strictly for the duration of the callback.
    internal Action<ReadOnlyMemory<char>, Uri, NativeFrameKind, string?>? BorrowedMessageReceived { get; init; }
    public required Action InvalidateDocument { get; init; }
    public required Action Closed { get; init; }
    /// <summary>Intercept a user close request. If present, do not destroy the native window;
    /// the core later calls CloseAsync after veto/deferral processing.</summary>
    public Action? CloseRequested { get; init; }
    /// <summary>Capture only native state here. The core defers application subscribers to a later UI turn.</summary>
    public Action<WindowEvent>? WindowChanged { get; init; }
    /// <summary>Capture native focus only; application handlers are deferred by the core.</summary>
    public Action<WebViewFocusChangedEvent>? WebViewFocusChanged { get; init; }
    /// <summary>NativeFiles mode only. Paths are copied by the core and never grant guest file authority.</summary>
    public Action<FileDragEvent>? FileDrag { get; init; }
}

/// <summary>Inject BootstrapScript exclusively in the committed main document.</summary>
public sealed record DocumentActivation(string Epoch, string Capability, string BootstrapScript)
{
    /// <summary>No document authority was admitted. Do not publish an activated native lease or execute bootstrap;
    /// the core requests a fresh native handshake after ownership stabilizes when one is needed.</summary>
    public bool IsDeferred { get; init; }
    public static DocumentActivation Deferred { get; } = new(string.Empty, string.Empty, string.Empty) { IsDeferred = true };
}

public sealed record ResourceRequest(Uri Uri, string Method,
    IReadOnlyList<KeyValuePair<string, string>> Headers, ReadOnlyMemory<byte> Body)
{
    /// <summary>WKWebView stream or large request body. Body is empty in this case.
    /// Read during the handler call. The backend closes the stream when the handler returns.</summary>
    public Stream? BodyStream { get; init; }
}

/// <summary>The backend retains Body until the engine has consumed the response.
/// Handlers return the representation bytes for HEAD too; backends preserve its length and suppress transfer.</summary>
public sealed record ResourceResponse(int Status, string ContentType, ReadOnlyMemory<byte> Body,
    IReadOnlyList<KeyValuePair<string, string>>? Headers = null)
{
    /// <summary>Optional nonnegative HEAD representation length without buffering its bytes.
    /// Backends ignore this value for other methods and always suppress HEAD body transfer.</summary>
    public long? HeadRepresentationLength { get; init; }

    /// <summary>Single-use content transferred to the backend. Body is empty for streamed responses.</summary>
    public Stream? BodyStream { get; private init; }
    private long StreamLength { get; init; }
    public long BodyLength => BodyStream is null ? Body.Length : StreamLength;

    /// <summary>Transfer a readable stream at its current position. The backend reads exactly
    /// length bytes, or none for HEAD, and disposes the stream on completion, failure or cancellation.</summary>
    public static ResourceResponse FromStream(int status, string contentType, Stream body, long length,
        IReadOnlyList<KeyValuePair<string, string>>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!body.CanRead) throw new ArgumentException("The resource stream must be readable.", nameof(body));
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new(status, contentType, default, headers) { BodyStream = body, StreamLength = length };
    }

    internal long RepresentationLength(bool head)
    {
        long length = head ? HeadRepresentationLength ?? BodyLength : BodyLength;
        return length < 0 ? throw new InvalidDataException("A HEAD representation length cannot be negative.") : length;
    }

    internal async Task CopyStreamAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, CancellationToken token)
    {
        long remaining = BodyLength;
        var buffer = new byte[(int)Math.Min(remaining, 64 * 1024)];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int count = await BodyStream!.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("The resource ended before its declared length.");
            token.ThrowIfCancellationRequested();
            await write(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            remaining -= count;
        }
    }
}

public enum DesktopSessionState { Created, Starting, Running, Stopping, Stopped }
