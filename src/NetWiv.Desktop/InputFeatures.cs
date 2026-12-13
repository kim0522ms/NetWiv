namespace NetWiv.Desktop;

/// <summary>Controls how focus enters the browser, not repeated Tab traversal within a focused document.</summary>
public enum WebViewFocusDirection
{
    /// <summary>Restore the browser's current focus target.</summary>
    Programmatic,
    /// <summary>Enter the browser at its first focusable element.</summary>
    Next,
    /// <summary>Enter the browser at its last focusable element.</summary>
    Previous
}
// WebKit native responder entry does not select a document tab stop. Only inspect the
// current top-level document; never cross an iframe or a shadow root boundary.
internal static class WebKitFocus
{
    internal static string Entry(WebViewFocusDirection direction) => $$"""
        (() => {
          const stops = Array.from(document.querySelectorAll('*')).filter(node =>
            node.tabIndex >= 0 && !node.matches(':disabled') && !node.closest('[inert]') &&
            node.getClientRects().length && getComputedStyle(node).visibility === 'visible');
          const order = node => node.tabIndex || Infinity;
          stops.sort((a, b) => order(a) - order(b));
          {{(direction == WebViewFocusDirection.Previous ? "stops.reverse();" : "")}}
          for (const node of stops) {
            node.focus();
            if (document.activeElement === node) break;
          }
        })();
        """;
}

internal enum EditCommand { Undo, Redo, Cut, Copy, Paste, SelectAll }
internal interface IWindowMenuTarget
{
    void ExecuteEdit(EditCommand command);
    void ToggleFullscreen();
}

public enum ExternalDropMode { Browser, Disabled, NativeFiles }

[Flags]
public enum WebViewInputCapabilities
{
    None = 0, Focus = 1, FocusTraversal = 2, FocusEvents = 4,
    DisableExternalDrop = 8, NativeFileDrop = 16
}

/// <summary>Engine-observed logical focus. This is distinct from OS foreground/keyboard focus;
/// a nonfocusable native window can still contain logically focused DOM content.</summary>
public sealed record WebViewFocusChangedEvent(bool Focused);
public enum FileDragKind { Entered, Over, Left, Dropped }

/// <summary>Native file-drag observation in WebView-local logical coordinates. Paths are host-only;
/// observing a path neither grants guest access nor opens or imports the file.</summary>
public sealed record FileDragEvent(FileDragKind Kind, LogicalPoint Position, IReadOnlyList<string> Paths)
{
    /// <summary>Logical client position in the owning window at native ingress.</summary>
    public LogicalPoint WindowPosition { get; init; } = Position;
}

public sealed partial class DesktopWindow
{
    /// <summary>Host-only drag from any owned view. The source view retains local coordinates.</summary>
    public event Action<DesktopWebView, FileDragEvent>? FileDrag;
    internal void NotifyFileDrag(DesktopWebView source, FileDragEvent change) => FileDrag?.Invoke(source, change);
}

/// <summary>Optional engine-owned input controls. Text entry and IME remain browser responsibilities.
/// Unsupported operations throw before changing native state.</summary>
public interface IWebViewInputHost
{
    WebViewInputCapabilities InputCapabilities { get; }
    ValueTask FocusAsync(WebViewFocusDirection direction);
    ValueTask SetExternalDropModeAsync(ExternalDropMode mode);
}

public sealed partial class DesktopWebView
{
    private long inputGeneration;
    private int inputTransitions;
    public event Action<WebViewFocusChangedEvent>? FocusChanged;
    public event Action<FileDragEvent>? FileDrag;

    public async ValueTask<WebViewInputCapabilities> GetInputCapabilitiesAsync(CancellationToken beforeAdmission = default)
    {
        var host = await ReadyAsync().ConfigureAwait(false);
        return await Dispatcher.InvokeAsync(() =>
        {
            ThrowIfInputClosed();
            return (host as IWebViewInputHost)?.InputCapabilities ?? WebViewInputCapabilities.None;
        }, beforeAdmission).ConfigureAwait(false);
    }

    public ValueTask FocusAsync(WebViewFocusDirection direction = WebViewFocusDirection.Programmatic,
        CancellationToken beforeAdmission = default)
    {
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        var required = direction == WebViewFocusDirection.Programmatic ? WebViewInputCapabilities.Focus
            : WebViewInputCapabilities.Focus | WebViewInputCapabilities.FocusTraversal;
        return Input(required, host => host.FocusAsync(direction), beforeAdmission);
    }

    public ValueTask SetExternalDropModeAsync(ExternalDropMode mode, CancellationToken beforeAdmission = default)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var required = mode switch
        {
            ExternalDropMode.Browser => WebViewInputCapabilities.None,
            ExternalDropMode.Disabled => WebViewInputCapabilities.DisableExternalDrop,
            _ => WebViewInputCapabilities.NativeFileDrop
        };
        return Input(required, host =>
        {
            InvalidateInputEvents();
            return host.SetExternalDropModeAsync(mode);
        }, beforeAdmission);
    }

    private ValueTask Input(WebViewInputCapabilities required, Func<IWebViewInputHost, ValueTask> operation,
        CancellationToken beforeAdmission) => Mutate(host => host is IWebViewInputHost input
            && (input.InputCapabilities & required) == required ? operation(input)
            : throw new NotSupportedException("The backend does not support this WebView input operation."), beforeAdmission);

    internal void InvalidateInputEvents() => Interlocked.Increment(ref inputGeneration);
    private void BeginInputTransition() { Interlocked.Increment(ref inputTransitions); InvalidateInputEvents(); }
    private void EndInputTransition() { InvalidateInputEvents(); Interlocked.Decrement(ref inputTransitions); }
    internal void ClearInputEvents()
    {
        InvalidateInputEvents();
        FocusChanged = null;
        FileDrag = null;
    }
    internal void QueueFocusChanged(WebViewFocusChangedEvent change)
    {
        ArgumentNullException.ThrowIfNull(change);
        QueueInputEvent(() => FocusChanged?.Invoke(change));
    }
    internal void QueueFileDrag(FileDragEvent change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!Enum.IsDefined(change.Kind) || !double.IsFinite(change.Position.X) || !double.IsFinite(change.Position.Y)
            || !double.IsFinite(change.WindowPosition.X) || !double.IsFinite(change.WindowPosition.Y))
            throw new ArgumentException("A file drag requires a defined kind and finite local position.", nameof(change));
        ArgumentNullException.ThrowIfNull(change.Paths);
        if (change.Paths.Count > 1024) throw new ArgumentException("The native file drag contains too many paths.", nameof(change));
        var paths = change.Paths.ToArray();
        if (paths.Any(path => string.IsNullOrEmpty(path) || path.Contains('\0'))
            || paths.Sum(path => (long)path.Length) > 1024 * 1024)
            throw new ArgumentException("The native file drag contains invalid or oversized paths.", nameof(change));
        var snapshot = change with { Paths = Array.AsReadOnly(paths) };
        var owner = Parent;
        QueueInputEvent(() =>
        {
            if (!ReferenceEquals(Parent, owner)) return;
            var generation = Interlocked.Read(ref inputGeneration);
            FileDrag?.Invoke(snapshot);
            if (!IsClosed && !owner.IsClosed && ReferenceEquals(Parent, owner) && generation == Interlocked.Read(ref inputGeneration)
                && owner.Session.State == DesktopSessionState.Running) owner.NotifyFileDrag(this, snapshot);
        });
    }
    private void QueueInputEvent(Action deliver)
    {
        var owner = Parent;
        var generation = Interlocked.Read(ref inputGeneration);
        if (Volatile.Read(ref inputTransitions) != 0 || IsClosed || owner.IsClosed || owner.Session.State != DesktopSessionState.Running) return;
        try
        {
            Dispatcher.PostSystem(() =>
            {
                if (Volatile.Read(ref inputTransitions) != 0 || generation != Interlocked.Read(ref inputGeneration) || !ReferenceEquals(owner, Parent)
                    || IsClosed || owner.IsClosed || owner.Session.State != DesktopSessionState.Running) return;
                using var scope = UiExecutionContext.Suppress();
                deliver();
            });
        }
        catch (InvalidOperationException error) { owner.FailIfRunning(error); }
    }
    private void ThrowIfInputClosed()
    {
        if (IsClosed || Parent.IsClosed || Parent.Session.State != DesktopSessionState.Running)
            throw new ObjectDisposedException(nameof(DesktopWebView));
    }
}
