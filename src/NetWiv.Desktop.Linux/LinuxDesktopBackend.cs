using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace NetWiv.Desktop.Linux;

/// <summary>A GTK3/WebKitGTK 4.1 backend. Run owns the calling thread until shutdown.</summary>
public sealed partial class LinuxDesktopBackend : IDesktopBackend
{
    private static int gtkOwnerThread;
    private static int activeBackend;
    private readonly HashSet<LinuxWindow> _windows = [];
    private readonly Dictionary<BrowserContextOptions, LinuxBrowserContext> _contexts = [];
    private readonly object _wakeLock = new();
    private nint _loop, _source, _root;
    private bool _used, _stopRequested;
    private volatile bool _running;
    private int _nativeOperations;
    private Exception? _failure;
    private DesktopBackendContext? _context;
    private bool _stopStarted;
    private volatile bool _finishNativeStopPending;
    public bool SupportsWindowFocusPolicy { get; private set; }
    internal QueuedUiDispatcher Dispatcher { get; private set; } = null!;
    internal bool IsNativeStateReleased => _root == 0 && _loop == 0 && _source == 0 && _windows.Count == 0 && _contexts.Count == 0 && _nativeOperations == 0 && PointerConstraints is null;

    public void Run(DesktopBackendContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_used) throw new InvalidOperationException("A backend is single-use.");
        _used = true;
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("GTK requires Linux.");
        var thread = Environment.CurrentManagedThreadId;
        var ownerThread = Interlocked.CompareExchange(ref gtkOwnerThread, thread, 0);
        if (ownerThread != 0 && ownerThread != thread) throw new InvalidOperationException("GTK must remain on its original UI thread.");
        if (Interlocked.CompareExchange(ref activeBackend, 1, 0) != 0) throw new InvalidOperationException("Only one GTK desktop event loop can run in a process.");
        if (Native.gtk_init_check(0, 0) == 0) { activeBackend = 0; throw new InvalidOperationException("GTK could not connect to a display."); }
        SupportsWindowFocusPolicy = Native.Utf8(FeatureNative.g_type_name_from_instance(FeatureNative.gdk_display_get_default())) == "GdkX11Display";
        _context = context;
        _loop = Native.g_main_loop_new(Native.g_main_context_default(), 0);
        _root = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        Dispatcher = new QueuedUiDispatcher(Wake) { RequestApplicationStop = RequestStop, TopLevels = [] };
        Dispatcher.Faulted += Fail;
        _running = true;
        try
        {
            if (Native.Utf8(FeatureNative.g_type_name_from_instance(FeatureNative.gdk_display_get_default())) == "GdkWaylandDisplay")
                PointerConstraints = WaylandPointerConstraints.Connect(this);
            context.Start(Dispatcher, new Uri("netwiv://app/"));
            Native.g_main_loop_run(_loop);
        }
        finally
        {
            _running = false;
            context.Stopping();
            foreach (var window in _windows.ToArray()) window.CloseOnUi();
            PointerConstraints?.Dispose();
            PointerConstraints = null;
            Dispatcher.Stop();
            lock (_wakeLock)
            {
                if (_source != 0)
                {
                    Native.g_source_destroy(_source);
                    Native.g_source_unref(_source);
                    _source = 0;
                }
            }
            Native.g_main_loop_unref(_loop);
            _loop = 0;
            GCHandle.FromIntPtr(_root).Free();
            _root = 0;
            context.Stopped();
            Volatile.Write(ref activeBackend, 0);
        }
        if (_failure is not null) throw new InvalidOperationException("The GTK session failed.", _failure);
    }

    public void RequestStop()
    {
        if (!_running) return;
        try { Dispatcher.PostSystem(StopOnUi); }
        catch (InvalidOperationException error) { Fail(error); }
    }

    public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView,
        WebViewCallbacks callbacks, CancellationToken beforeAdmission = default) =>
        CreateViewAsync<IWindowHost>(webView, () =>
        {
            var host = new LinuxWindow(this, window, webView, callbacks);
            _windows.Add(host);
            Dispatcher.TopLevels!.Add(host);
            try { Dispatcher.TopLevelAdded?.Invoke(host); }
            catch { host.CloseOnUi(notify: false); throw; }
            return host;
        }, beforeAdmission);

    internal void Remove(LinuxWindow window) { Dispatcher.TopLevels!.Remove(window); _windows.Remove(window); hiddenByApplication.Remove(window); }
    /// <summary>Creates a view on the UI thread. A closed persistent profile is opened after its engine has released it.
    /// The wait does not block the UI thread. An engine that never ends delays the view for ten seconds at most.</summary>
    internal ValueTask<T> CreateViewAsync<T>(WebViewOptions options, Func<T> create, CancellationToken beforeAdmission) where T : class =>
        LinuxProfile.Existing(options) is { } profile ? CreateAfterReleaseAsync(profile, create, beforeAdmission) : Dispatcher.InvokeAsync(create, beforeAdmission);
    private async ValueTask<T> CreateAfterReleaseAsync<T>(string profile, Func<T> create, CancellationToken beforeAdmission) where T : class
    {
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); ;)
        {
            var busy = waited.Elapsed < TimeSpan.FromSeconds(10) && await Task.Run(() => LinuxProfile.IsBeingReleased(profile), beforeAdmission).ConfigureAwait(false);
            var view = await Dispatcher.InvokeAsync(() => busy && !IsOpen(profile) ? null : create(), beforeAdmission).ConfigureAwait(false);
            if (view is not null) return view;
            await Task.Delay(20, beforeAdmission).ConfigureAwait(false);
        }
    }
    private bool IsOpen(string profile) => _contexts.Keys.Any(key => !key.Ephemeral && Path.Combine(key.Directory!, key.ProfileId) == profile);

    internal LinuxBrowserContext AcquireContext(WebViewOptions options)
    {
        if (options.Context is { BrowserExtensionsEnabled: true } or { FluentScrollbars: true })
            throw new NotSupportedException("The requested browser policy requires WebView2.");
        if (options.Context?.GeneralAutofillEnabled is not null)
            throw new NotSupportedException("WebKitGTK does not expose a general-autofill override.");
        var key = options.Context ?? (options.ProfileDirectory is { } directory
            ? new BrowserContextOptions { Ephemeral = false, Directory = directory } : new BrowserContextOptions { ProfileId = Guid.NewGuid().ToString("N") });
        if (key.AdditionalBrowserArguments.Count != 0) throw new NotSupportedException("WebKitGTK does not provide arbitrary per-context browser argument tokens.");
        key = key with { AdditionalBrowserArguments = Array.Empty<string>() };
        if (key.Ephemeral && key.Directory is not null) throw new ArgumentException("Ephemeral contexts cannot specify a persistent directory.");
        if (string.IsNullOrWhiteSpace(key.ProfileId) || key.ProfileId is "." or ".." || key.ProfileId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new ArgumentException("A profile ID must be an ASCII path component.");
        if (!key.Ephemeral)
        {
            if (key.Directory is null || !Path.IsPathFullyQualified(key.Directory)) throw new ArgumentException("A persistent browser context requires an absolute directory.");
            key = key with { Directory = Path.GetFullPath(key.Directory) };
            if (_contexts.Keys.Any(other => !other.Ephemeral && other.Directory == key.Directory && other.ProfileId == key.ProfileId && other != key))
                throw new InvalidOperationException("The persistent profile is already open with conflicting context options.");
        }
        if (_contexts.TryGetValue(key, out var existing)) return existing;
        var context = new LinuxBrowserContext(this, key);
        _contexts.Add(key, context);
        return context;
    }
    internal void ReleaseContext(BrowserContextOptions key, LinuxBrowserContext context)
    {
        if (_contexts.TryGetValue(key, out var current) && ReferenceEquals(current, context)) _contexts.Remove(key);
    }
    internal void BeginNativeOperation() => _nativeOperations++;
    internal void EndNativeOperation()
    {
        _nativeOperations--;
        QuitWhenDrained();
    }
    private void QuitWhenDrained()
    {
        if (_stopRequested && _nativeOperations == 0) Native.g_main_loop_quit(_loop);
    }
    internal void Fail(Exception error)
    {
        Interlocked.CompareExchange(ref _failure, error, null);
        if (_running) { Dispatcher.CloseAdmission(error); Wake(); }
    }

    private void StopOnUi()
    {
        if (_stopStarted) return;
        _stopStarted = true;
        _ = PrepareStopAsync();
    }
    private async Task PrepareStopAsync()
    {
        try { if (_context is not null) await _context.PrepareStopAsync().ConfigureAwait(false); }
        catch (Exception error) { Interlocked.CompareExchange(ref _failure, error, null); }
        try
        {
            await Dispatcher.InvokeSystemAsync(() => { FinishStopOnUi(); return true; }).ConfigureAwait(false);
        }
        catch (InvalidOperationException error)
        {
            Interlocked.CompareExchange(ref _failure, error, null);
            _finishNativeStopPending = true;
            Wake();
        }
    }
    private void FinishStopOnUi()
    {
        _stopRequested = true;
        foreach (var window in _windows.ToArray()) window.CloseOnUi();
        QuitWhenDrained();
    }

    private unsafe void Wake()
    {
        // Attach a source rather than invoke_full: even a post from GTK must run in a later turn.
        // The lock only protects source ownership; no GTK or user callbacks run under it.
        lock (_wakeLock)
        {
            if (!_running || _source != 0) return;
            _source = Native.g_idle_source_new();
            Native.g_source_set_callback(_source,
                (nint)(delegate* unmanaged[Cdecl]<nint, int>)&OnWake, _root, 0);
            if (Native.g_source_attach(_source, Native.g_main_context_default()) == 0)
            {
                Native.g_source_unref(_source);
                _source = 0;
                throw new InvalidOperationException("GLib rejected the dispatcher source.");
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnWake(nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var owner = (LinuxDesktopBackend)GCHandle.FromIntPtr(data).Target!;
        try
        {
            lock (owner._wakeLock)
            {
                Native.g_source_unref(owner._source);
                owner._source = 0;
            }
            if (Interlocked.Exchange(ref owner._releasePending, 0) != 0)
                foreach (var window in owner._windows) window.ReleaseConfinement(cancelledOnly: true);
            if (owner._finishNativeStopPending) owner.FinishStopOnUi();
            else
            {
                if (owner._failure is not null) owner.StopOnUi();
                owner.Dispatcher.Drain();
            }
        }
        catch (Exception error) { owner.Fail(error); }
        return 0;
    }

    internal static string Quote(string value) => "\"" + JsonEncodedText.Encode(value).ToString() + "\"";
}
