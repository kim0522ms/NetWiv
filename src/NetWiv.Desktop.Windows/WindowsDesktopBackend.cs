using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

/// <summary>A Rust-free Win32/WebView2 host. Run must own the application's STA thread.</summary>
/// <remarks>
/// Automatic hosting selects composition for <see cref="ExternalDropMode.NativeFiles"/> and windowed
/// hosting for other modes. Options can select composition independently of external drop behavior.
/// Each view retains its hosting model; a windowed view cannot switch to NativeFiles.
/// NativeFiles consumes COPY-capable CF_HDROP paths for host callbacks; it does not expose paths
/// to the DOM or import virtual files. Browser mode delegates drag handling to WebView2.
/// NativeFiles cannot distinguish an internal browser drag from another native source and
/// rejects unsupported formats instead of forwarding them to the document.
/// Window focusability governs OS activation/keyboard acquisition, not DOM logical focus.
/// A thread-local native focus hook preserves that policy while browser mouse input remains active.
/// </remarks>
public sealed partial class WindowsDesktopBackend : IDesktopBackend
{
    public bool SupportsWindowFocusPolicy => true;
    private static readonly ConcurrentDictionary<nint, WindowsDesktopBackend> Pumps = new();
    private const uint WakeMessage = 0x8001;
    private readonly List<WindowsWindow> _windows = [];
    internal int OwnedWindowCount => _windows.Count;
    internal IReadOnlyList<WindowsWindow> WindowsOnUiThread => _windows;
    internal int PendingBrowserPolicyCount => _windows.Count(window => window.IsWaitingForBrowserPolicy);
    private readonly List<Task> _creations = [];
    private readonly List<Task> _profileCleanup = [];
    private static readonly object ProfileGate = new();
    private static readonly Dictionary<string, (string OptionsKey, int Owners, SemaphoreSlim PolicyGate)> Profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State, bool Native)> _continuations = new();
    private readonly object _wakeGate = new();
    private QueuedUiDispatcher? _dispatcher;
    private DesktopBackendContext? _context;
    private nint _wakeWindow;
    private int _running;
    private bool _stopping;
    private bool _shutdownComplete;
    private bool _wakeOpen;
    private int _stopRequested;
    private Exception? _failure;
    internal IUiDispatcher Dispatcher => _dispatcher ?? throw new InvalidOperationException("The event loop is not running.");
    internal bool IsStopping => _stopping || _context?.IsStopping == true || _dispatcher is { IsAdmissionOpen: false };
    internal string WindowClassName { get; private set; } = "";
    internal void PostNativeContinuation(Action operation)
    {
        lock (_wakeGate)
        {
            if (!_wakeOpen) throw new InvalidOperationException("The native UI pump has stopped.");
            _continuations.Enqueue((static state => ((Action)state!)(), operation, true));
            NativeMethods.Check(NativeMethods.PostMessage(_wakeWindow, WakeMessage, 0, 0));
        }
    }

    /// <summary>Called before native message translation, for native menu accelerators.</summary>
    public Func<nint, uint, nuint, nint, bool>? MessageFilter { get; set; }

    public unsafe void Run(DesktopBackendContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The Windows backend requires Windows.");
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) throw new InvalidOperationException("Mark the application's Main method [STAThread].");
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidOperationException("A backend cannot be restarted.");
        _context = context;
        bool comInitialized = false;
        string? pumpClass = null;
        nint oldDpi = 0;
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        try
        {
            NativeMethods.Check(NativeMethods.OleInitialize(0));
            comInitialized = true;
            oldDpi = NativeMethods.SetThreadDpiAwarenessContext(new nint(-4));
            WindowClassName = "NetWiv.Window." + Guid.NewGuid().ToString("N");
            RegisterClass(WindowClassName, &WindowsWindow.WindowProcedure);
            pumpClass = "NetWiv.Pump." + Guid.NewGuid().ToString("N");
            RegisterClass(pumpClass, &PumpProcedure);
            _wakeWindow = NativeMethods.CreateWindow(0, pumpClass, "", 0, 0, 0, 0, 0, new nint(-3), 0, NativeMethods.GetModuleHandle(null), 0);
            if (_wakeWindow == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            Pumps[_wakeWindow] = this;
            lock (_wakeGate) _wakeOpen = true;
            _dispatcher = new QueuedUiDispatcher(() => NativeMethods.Check(NativeMethods.PostMessage(_wakeWindow, WakeMessage, 0, 0)), nativeMessageFilters: this) { TopLevels = [] };
            _dispatcher.Faulted += Fail;
            InstallFocusHook();
            SynchronizationContext.SetSynchronizationContext(new UiContext(this));
            // Start is queued: the native pump is running before WebView2 creation begins.
            _dispatcher.Post(() => context.Start(_dispatcher, new Uri("https://netwiv.localhost/")));
            while (true)
            {
                int result = NativeMethods.GetMessage(out Message message, 0, 0, 0);
                if (result == 0)
                {
                    if (_shutdownComplete) break;
                    BeginStop();
                    continue;
                }
                if (result < 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                if (FilterMessage(message)) continue;
                NativeMethods.TranslateMessage(in message);
                NativeMethods.DispatchMessage(in message);
            }
        }
        catch (Exception error) { _failure ??= error; }
        finally
        {
            if (!_stopping) { _stopping = true; context.Stopping(); }
            foreach (WindowsWindow window in _windows.ToArray())
            { try { window.Destroy(); } catch (Exception error) { _failure ??= error; } }
            try { UninstallFocusHook(); } catch (Exception error) { _failure ??= error; }
            _dispatcher?.Stop(_failure);
            lock (_wakeGate) _wakeOpen = false;
            // Application code that awaited shutdown still has to finish, and to report its failure.
            // Native completions belong to destroyed owners and to this thread; they end with the loop.
            while (_continuations.TryDequeue(out var continuation))
                if (!continuation.Native) ContinueWithoutPump(continuation.Callback, continuation.State);
            if (_wakeWindow != 0) { Pumps.TryRemove(_wakeWindow, out _); NativeMethods.DestroyWindow(_wakeWindow); _wakeWindow = 0; }
            // Class names are unique per run and occupy a table that every program of the logon session shares.
            foreach (string? name in new[] { pumpClass, WindowClassName })
                if (!string.IsNullOrEmpty(name)) NativeMethods.UnregisterClass(name, NativeMethods.GetModuleHandle(null));
            SynchronizationContext.SetSynchronizationContext(previousContext);
            if (oldDpi != 0) NativeMethods.SetThreadDpiAwarenessContext(oldDpi);
            if (comInitialized) NativeMethods.OleUninitialize();
            context.Stopped();
        }
        if (_failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static unsafe void RegisterClass(string className, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> procedure)
    {
        fixed (char* name = className)
        {
            var definition = new WindowClass { Size = (uint)sizeof(WindowClass), Style = 8, ClassName = name, WindowProcedure = procedure, Instance = NativeMethods.GetModuleHandle(null) };
            if (NativeMethods.RegisterClass(ref definition) == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    public async ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default)
    {
        Task<IWindowHost> operation = await Dispatcher.InvokeAsync(() =>
        {
            if (_stopping) throw new ObjectDisposedException(nameof(WindowsDesktopBackend));
            var host = new WindowsWindow(this, window, webView, callbacks);
            _windows.Add(host);
            Task<IWindowHost> creation = host.CreateAsync();
            TrackCreation(creation);
            return creation;
        }, beforeAdmission).ConfigureAwait(false);
        return await operation.ConfigureAwait(false);
    }

    internal void WindowReady(WindowsWindow host)
    {
        _dispatcher!.TopLevels!.Add(host);
        _dispatcher.TopLevelAdded?.Invoke(host);
    }

    public void RequestStop()
    {
        Interlocked.Exchange(ref _stopRequested, 1);
        lock (_wakeGate)
        {
            if (!_wakeOpen) return;
            NativeMethods.Check(NativeMethods.PostMessage(_wakeWindow, WakeMessage, 0, 0));
        }
    }

    private async void BeginStop()
    {
        if (_stopping) return;
        _stopping = true;
        _context!.Stopping();
        try
        {
            await _context.PrepareStopAsync();
            WindowsWindow[] closing = _windows.ToArray();
            foreach (WindowsWindow window in closing) window.Destroy();
            // Pending COM callbacks still need the pump; close a late controller before exiting.
            try { await Task.WhenAll(_creations); } catch { }
            await Task.WhenAll(closing.Select(window => window.NativeClosed));
            await Task.WhenAll(_profileCleanup);
        }
        catch (Exception error) { _failure ??= error; }
        finally { _dispatcher!.Stop(_failure); _shutdownComplete = true; NativeMethods.PostQuitMessage(0); }
    }

    internal void WindowClosed(WindowsWindow window) { _dispatcher?.TopLevels!.Remove(window); _windows.Remove(window); _hiddenWindows.Remove(window); }
    internal void TrackCreation(Task creation)
    {
        _creations.Add(creation);
        _ = RemoveCompletedCreationAsync(creation);
    }
    private async Task RemoveCompletedCreationAsync(Task creation)
    {
        try { await creation; } catch { }
        finally { _creations.Remove(creation); }
    }
    internal SemaphoreSlim ReserveProfile(string directory, string optionsKey)
    {
        lock (ProfileGate)
        {
            if (Profiles.TryGetValue(directory, out var previous))
            {
                if (!string.Equals(optionsKey, previous.OptionsKey, StringComparison.Ordinal))
                    throw new InvalidOperationException("The persistent browser profile is already open with different browser options or autofill policy.");
                Profiles[directory] = (optionsKey, checked(previous.Owners + 1), previous.PolicyGate);
                return previous.PolicyGate;
            }
            var policyGate = new SemaphoreSlim(1, 1);
            Profiles.Add(directory, (optionsKey, 1, policyGate));
            return policyGate;
        }
    }
    internal void ReleaseProfile(string directory)
    {
        lock (ProfileGate)
        {
            if (!Profiles.TryGetValue(directory, out var profile)) return;
            if (profile.Owners == 1) Profiles.Remove(directory); else Profiles[directory] = (profile.OptionsKey, profile.Owners - 1, profile.PolicyGate);
        }
    }
    internal void RetireProfile(string profile, Task<bool> browserExited)
    {
        Task cleanup = Task.Run(async () =>
        {
            if (!await browserExited.ConfigureAwait(false)) return;
            // WebView2's browser process exits asynchronously after the last COM owner closes.
            // Delete only directories allocated by this backend, never an explicit profile.
            for (int attempt = 0; attempt < 40; attempt++)
            {
                try { if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true); return; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (attempt < 39) await Task.Delay(50).ConfigureAwait(false);
            }
        });
        _profileCleanup.Add(cleanup);
        _ = RemoveCompletedCleanupAsync(cleanup);
    }
    private async Task RemoveCompletedCleanupAsync(Task cleanup)
    {
        try { await cleanup; } catch (Exception error) { Fail(error); }
        finally { _profileCleanup.Remove(cleanup); }
    }
    internal void Fail(Exception error) { _failure ??= error; RequestStop(); }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint PumpProcedure(nint window, uint message, nuint wParam, nint lParam)
    {
        using var execution = UiExecutionContext.Suppress();
        if (message == WakeMessage && Pumps.TryGetValue(window, out WindowsDesktopBackend? backend))
        {
            try
            {
                if (Volatile.Read(ref backend._stopRequested) != 0) backend.BeginStop();
                backend._dispatcher!.Drain();
                for (int count = 0; count < 64 && backend._continuations.TryDequeue(out var continuation); count++)
                {
                    try { continuation.Callback(continuation.State); }
                    catch (Exception error) { backend.Fail(error); }
                }
                if (!backend._continuations.IsEmpty) NativeMethods.Check(NativeMethods.PostMessage(window, WakeMessage, 0, 0));
            }
            catch (Exception error) { backend.Fail(error); }
            return 0;
        }
        return NativeMethods.DefWindowProc(window, message, wParam, lParam);
    }

    // The UI thread no longer runs work. A continuation neither disappears nor fails its awaiter.
    private void ContinueWithoutPump(SendOrPostCallback callback, object? state) => ThreadPool.QueueUserWorkItem(_ =>
    {
        try { callback(state); }
        catch (Exception error) { _context?.Fail(error); }
    });

    private sealed class UiContext(WindowsDesktopBackend backend) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (backend._wakeGate)
            {
                if (!backend._wakeOpen) { backend.ContinueWithoutPump(callback, state); return; }
                backend._continuations.Enqueue((callback, state, false));
                NativeMethods.Check(NativeMethods.PostMessage(backend._wakeWindow, WakeMessage, 0, 0));
            }
        }
        public override void Send(SendOrPostCallback callback, object? state) => throw new NotSupportedException("Synchronous UI dispatch is not supported.");
    }
}
