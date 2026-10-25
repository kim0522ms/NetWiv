using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.MacOS;

/// <summary>AppKit backend. Run must be called on the process main thread.</summary>
public sealed partial class MacOSDesktopBackend : IDesktopBackend
{
    private readonly HashSet<MacOSWindowHost> _windows = [];
    private readonly object _applicationGate = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<Action> binaryCleanup = new();
    private QueuedUiDispatcher? _dispatcher;
    private DesktopBackendContext? _context;
    private nint _application;
    private bool _used;
    private volatile bool _stopping;
    private volatile bool _callbackFailure;
    private volatile bool _stopRequested;
    private bool _shutdownPreparing;
    private volatile bool _shutdownReady;
    private bool _nativeStopped;
    private Exception? _shutdownError;
    private Exception? _callbackError;
    internal QueuedUiDispatcher Dispatcher => _dispatcher ?? throw new InvalidOperationException("The desktop loop has not started.");
    internal bool IsStopping => _stopping || _context?.IsStopping == true || _dispatcher is { IsAdmissionOpen: false };

    public unsafe void Run(DesktopBackendContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            throw new PlatformNotSupportedException("The AppKit backend supports macOS arm64.");
        if (AppleNative.AbiVersion() != 7 || sizeof(AppleNative.WindowStateData) != 88 ||
            System.Runtime.InteropServices.Marshal.OffsetOf<AppleNative.WindowStateData>(nameof(AppleNative.WindowStateData.Focusable)) != 84 ||
            sizeof(AppleNative.WebViewStateData) != 24 || sizeof(AppleNative.MonitorData) != 80)
            throw new InvalidOperationException("The NetWiv Apple shim ABI does not match.");
        if (AppleNative.IsMainThread() == 0) throw new InvalidOperationException("AppKit requires the process main thread.");
        if (_used) throw new InvalidOperationException("A desktop backend cannot be restarted.");
        _used = true;
        _context = context;
        var root = GCHandle.Alloc(this);
        try
        {
            _application = AppleNative.ApplicationCreate(&Drain, &NativeApplicationEvent, GCHandle.ToIntPtr(root));
            if (_application == 0) throw new InvalidOperationException("AppKit initialization failed.");
            _dispatcher = new QueuedUiDispatcher(Wake);
            _dispatcher.Faulted += CallbackFailed;
            context.Start(_dispatcher, new Uri("netwiv://app/"));
            activationHandoffReady = true;
            foreach (var pending in startupEvents) pending(context);
            startupEvents.Clear();
            if (AppleNative.ApplicationRun(_application) == 0)
                throw new InvalidOperationException("The AppKit event loop failed.");
        }
        finally
        {
            startupEvents.Clear();
            if (!_nativeStopped && _application != 0 && _dispatcher is not null)
            {
                BeginStopOnUi();
                // Normal stop leaves Run only after lifecycle cleanup. If AppKit
                // returned unexpectedly, keep its pump available for async cleanup.
                if (!_nativeStopped) AppleNative.ApplicationRun(_application);
            }
            StopOnUi();
            lock (_applicationGate)
            {
                if (_application != 0) AppleNative.ApplicationRelease(_application);
                _application = 0;
                while (binaryCleanup.TryDequeue(out _)) { }
            }
            root.Free();
            context.Stopped();
        }
    }

    public void RequestStop()
    {
        _stopRequested = true;
        Wake();
    }

    public bool SupportsWindowFocusPolicy => true;

    public async ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView,
        WebViewCallbacks callbacks, CancellationToken beforeAdmission = default)
    {
        var lease = UiExecutionContext.Capture();
        var host = await Dispatcher.InvokeAsync(() =>
        {
            if (_stopping) throw new ObjectDisposedException(nameof(MacOSDesktopBackend));
            if (window.Width <= 0 || window.Height <= 0) throw new ArgumentOutOfRangeException(nameof(window));
            if (window.State == WindowState.Fullscreen && (!window.InitiallyFocused || !window.Focusable || !window.Enabled || !window.Visible))
                throw new NotSupportedException("AppKit fullscreen cannot be requested as a nonactivating initial state. Create the window normally, then explicitly activate and enter fullscreen.");
            if (webView.DevTools)
                throw new NotSupportedException("The macOS 12 baseline does not expose a supported inspectability API.");
            var host = new MacOSWindowHost(this, window, webView, callbacks);
            _windows.Add(host);
            try { host.NavigateInitial(); }
            catch { host.CloseOnUi(); throw; }
            return host;
        }, beforeAdmission).ConfigureAwait(false);
        try
        {
            await host.SetStateAsync(window.State).ConfigureAwait(false);
            await host.SetVisibleAsync(window.Visible).ConfigureAwait(false);
            if (window.InitiallyFocused && window.Visible && window.Enabled && window.Focusable && window.State != WindowState.Minimized)
                await host.RequestInitialFocusAsync().ConfigureAwait(false);
            lease.Validate();
            return host;
        }
        catch
        {
            await Dispatcher.InvokeSystemAsync(() => { host.CloseOnUi(); return true; }).ConfigureAwait(false);
            throw;
        }
    }

    internal void Remove(MacOSWindowHost window) => _windows.Remove(window);

    internal void PostBinaryCleanup(Action cleanup)
    {
        lock (_applicationGate)
        {
            if (_application == 0) return;
            binaryCleanup.Enqueue(cleanup);
            AppleNative.ApplicationWake(_application);
        }
    }

    internal void CallbackFailed() => CallbackFailed(new InvalidOperationException("An AppKit callback or resource completion failed."));

    internal void CallbackFailed(Exception error)
    {
        if (_stopping) return;
        Interlocked.CompareExchange(ref _callbackError, error, null);
        _callbackFailure = true;
        Wake();
    }

    private void Wake()
    {
        // Completion workers can race final teardown; do not signal a released
        // CFRunLoopSource after the native loop has returned.
        lock (_applicationGate)
            if (_application != 0) AppleNative.ApplicationWake(_application);
    }

    private void StopOnUi()
    {
        if (_nativeStopped) return;
        _nativeStopped = true;
        _stopping = true;
        try
        {
            _context?.Stopping();
            foreach (var window in _windows.ToArray())
            {
                try { window.CloseOnUi(); }
                catch (Exception error) { _context?.Fail(error); }
            }
        }
        finally
        {
            _dispatcher?.Stop();
            if (_application != 0) AppleNative.ApplicationStop(_application);
        }
    }

    private void BeginStopOnUi()
    {
        if (_shutdownPreparing) return;
        _shutdownPreparing = true;
        _stopping = true;
        startupEvents.Clear();
        _ = PrepareStopAsync();
    }

    private async Task PrepareStopAsync()
    {
        try { if (_context is not null) await _context.PrepareStopAsync().ConfigureAwait(false); }
        catch (Exception error) { _shutdownError = error; }
        finally { _shutdownReady = true; Wake(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Drain(nint context)
    {
        using var scope = UiExecutionContext.Suppress();
        var backend = (MacOSDesktopBackend)GCHandle.FromIntPtr(context).Target!;
        try
        {
            while (backend.binaryCleanup.TryDequeue(out var cleanup)) cleanup();
            if (backend._shutdownReady)
            {
                if (backend._shutdownError is { } shutdownError) backend._context?.Fail(shutdownError);
                backend.StopOnUi();
            }
            else if (backend._callbackFailure)
            {
                backend._context?.Fail(backend._callbackError!);
                backend.BeginStopOnUi();
                backend.Dispatcher.Drain();
            }
            else if (backend._stopRequested)
            {
                backend.BeginStopOnUi();
                backend.Dispatcher.Drain();
            }
            else backend.Dispatcher.Drain();
        }
        catch
        {
            try { backend.StopOnUi(); }
            catch { /* Never unwind through a CFRunLoop source callback. */ }
        }
    }
}
