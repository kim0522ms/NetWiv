using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NetWiv.BlazorHybrid.Aot;
using NetWiv.Runtime;

namespace NetWiv.BlazorHybrid;

/// <summary>Hosts Blazor components using an existing NetWiv desktop runtime.</summary>
/// <remarks>The supplied service provider remains owned by the caller. Managed hosting supports Windows, Linux and macOS.</remarks>
public sealed class BlazorDesktopRuntime : IDesktopRuntime
{
    internal const string Protocol = "netwiv-blazor";
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(5);
    private readonly IDesktopRuntime _runtime;
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, ViewState> _views;
    private readonly BlazorAotOptions? _aotOptions;
    private readonly object _gate = new();
    private readonly HashSet<Task> _pending = [];
    private Exception? _failure;
    private bool _started;
    private bool _nativeRunning;
    private bool _accepting;

    public BlazorDesktopRuntime(IDesktopRuntime runtime, IServiceProvider services, BlazorWebViewOptions options)
        : this(runtime, services, [options]) { }

    /// <summary>Registers independently hosted pages, including webviews created after startup.</summary>
    public BlazorDesktopRuntime(IDesktopRuntime runtime, IServiceProvider services, params BlazorWebViewOptions[] options)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        _aotOptions = services.GetService<BlazorAotOptions>()?.Snapshot();
        if (!RuntimeFeature.IsDynamicCodeSupported && _aotOptions is null)
            throw new PlatformNotSupportedException("NativeAOT Hybrid requires AddNetWivBlazorHybridAot with explicit component and interop registration.");
        BlazorWebViewManager.EnsureSupportedFrameworkVersion();
        if (_aotOptions is not null) AotFrameworkVersion.EnsureSupported();
        _views = SnapshotOptions(options).ToDictionary(option => option.WebviewLabel, option => new ViewState(option), StringComparer.Ordinal);
        _runtime = runtime;
        _services = services;
    }

    public void Run(RuntimeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("NetWiv Blazor Hybrid supports Windows, Linux and macOS execution.");
        if (context.IsolationProtocol is not null)
            throw new NotSupportedException("NetWiv Blazor Hybrid does not support the isolation security pattern.");
        lock (_gate)
        {
            if (_started) throw new InvalidOperationException("A BlazorDesktopRuntime instance can run only once.");
            _started = true;
            _accepting = true;
        }
        ExceptionDispatchInfo? runFailure = null;
        Exception? cleanupFailure = null;
        try
        {
            var windows = ConfigureWindows(context.Windows);
            // Native window creation can request assets before OnReady.
            foreach (var view in _views.Values.Where(view => view.Initial))
                GetSession(view, 0)!.Prepared.GetAwaiter().GetResult();
            var wrapped = context with
            {
                Windows = windows,
                UriSchemeProtocols = (context.UriSchemeProtocols ?? []).Append(Protocol).Distinct(StringComparer.Ordinal).ToArray(),
                InitializationScript = context.InitializationScript + "\n" + CreateInitializationScript(),
                OnMessage = message =>
                {
                    if (!message.Json.StartsWith(BlazorBridge.Prefix, StringComparison.Ordinal))
                    {
                        context.OnMessage(message);
                        return;
                    }
                    ReceiveMessage(message);
                },
                OnDocumentChanged = change =>
                {
                    if (_views.TryGetValue(change.WebviewLabel, out var view)) ChangeDocument(view, change);
                    context.OnDocumentChanged?.Invoke(change);
                },
                ResolveUriScheme = request => ResolveAssetAsync(request, context.ResolveUriScheme, context.ApplyAssetPolicy)
            };
            lock (_gate) _nativeRunning = true;
            _runtime.Run(wrapped);
        }
        catch (Exception error) { runFailure = ExceptionDispatchInfo.Capture(error); }
        finally
        {
            lock (_gate) _nativeRunning = false;
            try
            {
                RetireCurrent();
                DrainAsync().GetAwaiter().GetResult();
            }
            catch (Exception error) { cleanupFailure = error; }
        }
        var failure = runFailure?.SourceException ?? _failure;
        if (failure is not null && cleanupFailure is not null)
            throw new AggregateException("The runtime and Blazor cleanup both failed.", failure, cleanupFailure);
        if (cleanupFailure is not null) ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
        if (runFailure is not null) runFailure.Throw();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal static BlazorWebViewOptions[] SnapshotOptions(BlazorWebViewOptions[] options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Length == 0) throw new ArgumentException("Register at least one Blazor webview.", nameof(options));
        var labels = new HashSet<string>(StringComparer.Ordinal);
        return options.Select(option =>
        {
            ArgumentNullException.ThrowIfNull(option);
            var snapshot = option.Snapshot();
            if (!labels.Add(snapshot.WebviewLabel))
                throw new ArgumentException("Blazor webview labels must be unique.", nameof(options));
            if (snapshot.AppBaseUri != options[0].AppBaseUri)
                throw new ArgumentException("Blazor webviews must share the application origin.", nameof(options));
            return snapshot;
        }).ToArray();
    }

    private IReadOnlyList<WindowOptions> ConfigureWindows(IReadOnlyList<WindowOptions> windows)
    {
        string Configure(string label, string url)
        {
            if (!_views.TryGetValue(label, out var view)) return url;
            if (view.Initial) throw new InvalidOperationException("A configured Blazor label identifies more than one initial webview.");
            view.Initial = true;
            return view.Options.AppBaseUri.AbsoluteUri;
        }
        return windows.Select(window => window.Webviews is null
            ? window with { Url = Configure(window.Label, window.Url) }
            : window with { Webviews = window.Webviews.Select(view => view with { Url = Configure(view.Label, view.Url) }).ToArray() }
        ).ToArray();
    }

    private string CreateInitializationScript() => BlazorBridge.GetInitializationScript(_views.Keys.ToArray(), _views.Values.First().Options.AppBaseUri);

    private Session? GetSession(ViewState view, ulong documentId)
    {
        lock (_gate)
        {
            if (!_accepting || view.DocumentClosed || view.DocumentId != documentId) return null;
            if (view.Session is { } current) return current.DocumentId == documentId ? current : null;
            var session = new Session(view, documentId);
            session.Dispatcher.OperationStarted = operation => Observe(operation, session);
            view.Session = session;
            session.Prepared = session.Dispatcher.InvokeAsync(async () =>
            {
                IBlazorPageHost manager;
                if (_aotOptions is not null)
                    manager = new AotBlazorPageHost(_services, session.Dispatcher, view.Options, _aotOptions,
                        message => SendMessage(session, message), error => Observe(Task.FromException(error), session));
                else if (RuntimeFeature.IsDynamicCodeSupported)
                    manager = new ManagedBlazorPageHost(_services, session.Dispatcher, view.Options,
                        uri => Navigate(session, uri), message => SendMessage(session, message), task => Observe(task, session));
                else
                    throw new PlatformNotSupportedException("NativeAOT Hybrid requires AddNetWivBlazorHybridAot.");
                session.Host = manager;
                if (!session.Active) manager.Retire();
                try
                {
                    await manager.InitializeAsync();
                    return manager;
                }
                catch
                {
                    await manager.DisposeAsync();
                    throw;
                }
            });
            return session;
        }
    }

    private void ChangeDocument(ViewState view, RuntimeDocumentChange change)
    {
        Session? previous;
        lock (_gate)
        {
            if (!_accepting || change.DocumentId < view.DocumentId ||
                change.Closed && change.DocumentId != view.DocumentId) return;
            if (!change.Closed && change.DocumentId == view.DocumentId) return;
            view.DocumentId = change.DocumentId;
            view.DocumentClosed = change.Closed;
            previous = view.Session;
            view.Session = null;
            if (previous is not null)
            {
                previous.Active = false;
                previous.Host?.Retire();
            }
            if (!change.Closed) GetSession(view, change.DocumentId);
            if (previous is not null) Retire(previous);
        }
    }

    private void ReceiveMessage(RuntimeMessage message)
    {
        if (!_views.TryGetValue(message.WebviewLabel, out var view) || message.DocumentId == 0 ||
            !BlazorAppOrigin.Matches(message.Source, view.Options.AppBaseUri)) return;
        Session? session;
        lock (_gate)
            session = _accepting && view.Session is { Active: true } current && current.DocumentId == message.DocumentId ? current : null;
        if (session is null) return;
        _ = session.Dispatcher.InvokeAsync(async () =>
        {
            var manager = await session.Prepared;
            if (IsCurrent(session))
            {
                var payload = message.Json[BlazorBridge.Prefix.Length..];
                await manager.ReceiveAsync(message.Source, payload);
            }
        });
    }

    private async ValueTask<AssetResponse?> ResolveAssetAsync(AssetRequest request,
        Func<AssetRequest, ValueTask<AssetResponse?>>? fallback, Func<AssetRequest, AssetResponse, AssetResponse>? policy)
    {
        var origin = _views.Values.First().Options.AppBaseUri;
        var uri = request.Uri;
        if (BlazorAppOrigin.Matches(uri, BlazorAppOrigin.Native))
            // Concatenation preserves root paths beginning with // and escaped path/query bytes.
            uri = new Uri(origin.GetLeftPart(UriPartial.Authority) + uri.PathAndQuery);
        if (!BlazorAppOrigin.Matches(uri, origin)) return fallback is null ? null : await fallback(request);
        if (request.WebviewLabel is null || !_views.TryGetValue(request.WebviewLabel, out var view)) return new AssetResponse(403, "text/plain", "Forbidden"u8.ToArray());
        var session = GetSession(view, request.DocumentId);
        if (session is null) return new AssetResponse(410, "text/plain", "Document closed"u8.ToArray());
        return await session.Dispatcher.InvokeAsync(async () =>
        {
            var manager = await session.Prepared;
            if (!IsCurrent(session)) return new AssetResponse(410, "text/plain", "Document closed"u8.ToArray());
            var response = manager.TryGetResponse(request with { Uri = uri });
            if (response is not null && policy is not null) response = policy(request, response);
            return response is not null && request.Method == "HEAD" ? response with { Body = ReadOnlyMemory<byte>.Empty } : response;
        });
    }

    private bool IsCurrent(Session session)
    {
        lock (_gate) return _accepting && session.Active && ReferenceEquals(session.View.Session, session);
    }

    private void SendMessage(Session session, string message)
    {
        if (IsCurrent(session) && session.DocumentId != 0)
            _runtime.EvaluateScript(session.View.Options.WebviewLabel, BlazorBridge.GetReceiveScript(message), session.DocumentId);
    }

    private void Navigate(Session session, Uri uri)
    {
        if (!IsCurrent(session)) return;
        var args = JsonSerializer.SerializeToElement(new BlazorNavigationRequest(session.View.Options.WebviewLabel, uri.AbsoluteUri),
            BlazorJsonContext.Default.BlazorNavigationRequest);
        Observe(_runtime.InvokeAsync("webview.navigate", args,
            new RuntimeCommandContext(session.View.Options.WebviewLabel, session.View.Options.AppBaseUri, true,
                DocumentId: session.DocumentId, IsBackend: true)), session);
    }

    private void RetireCurrent()
    {
        lock (_gate)
        {
            _accepting = false;
            foreach (var view in _views.Values)
            {
                var session = view.Session;
                view.Session = null;
                if (session is null) continue;
                session.Active = false;
                session.Host?.Retire();
                Retire(session);
            }
        }
    }

    private void Retire(Session session) => _ = session.Dispatcher.InvokeAsync(async () =>
    {
        IBlazorPageHost manager;
        try { manager = await session.Prepared; }
        catch { return; } // Preparation already disposed its partially initialized manager.
        await manager.DisposeAsync();
    });

    private void Observe(Task operation, Session session)
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending.Add(observed.Task);
        _ = CompleteAsync(operation, observed, session);
    }

    private async Task CompleteAsync(Task operation, TaskCompletionSource observed, Session session)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception error)
        {
            if (session.Host?.IsExpectedDisconnect(error) == true) return;
            bool running;
            lock (_gate)
            {
                _failure ??= error;
                running = _nativeRunning;
            }
            if (running)
            {
                try { Exit(1); }
                catch { } // The native runtime may already have completed shutdown.
            }
        }
        finally
        {
            observed.TrySetResult();
            lock (_gate) _pending.Remove(observed.Task);
        }
    }

    private async Task DrainAsync()
    {
        using var timeout = new CancellationTokenSource(CleanupTimeout);
        try
        {
            while (true)
            {
                Task[] pending;
                lock (_gate) pending = _pending.ToArray();
                if (pending.Length == 0) return;
                await Task.WhenAll(pending).WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        { throw new TimeoutException("Blazor component cleanup did not complete within five seconds."); }
        catch { } // Individual failures are retained by CompleteAsync.
    }

    public void Dispatch(Action action) => _runtime.Dispatch(action);
    public Task<string> ResolveDirectoryAsync(int directory, string? path, string identifier, CancellationToken cancellationToken = default) =>
        _runtime.ResolveDirectoryAsync(directory, path, identifier, cancellationToken);
    public Task<JsonElement> InvokeAsync(string command, JsonElement args, CancellationToken cancellationToken = default) =>
        _runtime.InvokeAsync(command, args, cancellationToken);
    public Task<JsonElement> InvokeAsync(string command, JsonElement args, RuntimeCommandContext context, CancellationToken cancellationToken = default) =>
        _runtime.InvokeAsync(command, args, context, cancellationToken);
    public Task<RuntimeInvokeResponse> InvokeResponseAsync(string command, JsonElement args, RuntimeCommandContext context, CancellationToken cancellationToken = default) =>
        _runtime.InvokeResponseAsync(command, args, context, cancellationToken);
    public void EvaluateScript(string webviewLabel, string script) => _runtime.EvaluateScript(webviewLabel, script);
    public void EvaluateScript(string webviewLabel, string script, ulong documentId) => _runtime.EvaluateScript(webviewLabel, script, documentId);
    public Task<JsonElement> EvaluateScriptAsync(string webviewLabel, string script, ulong documentId, CancellationToken cancellationToken = default) =>
        _runtime.EvaluateScriptAsync(webviewLabel, script, documentId, cancellationToken);
    public void Exit(int exitCode = 0)
    {
        RetireCurrent();
        _runtime.Exit(exitCode);
    }

    private sealed class ViewState(BlazorWebViewOptions options)
    {
        internal BlazorWebViewOptions Options { get; } = options;
        internal bool Initial { get; set; }
        internal ulong DocumentId { get; set; }
        internal bool DocumentClosed { get; set; }
        internal Session? Session { get; set; }
    }

    private sealed class Session(ViewState view, ulong documentId)
    {
        internal ViewState View { get; } = view;
        internal ulong DocumentId { get; } = documentId;
        internal BlazorDispatcher Dispatcher { get; } = new();
        internal IBlazorPageHost? Host { get; set; }
        internal bool Active { get; set; } = true;
        internal Task<IBlazorPageHost> Prepared { get; set; } = null!;
    }
}
