using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;

internal static partial class MacCloseSmoke
{
    internal static int Run()
    {
        var builder = DesktopApplication.CreateBuilder(new MacOSDesktopBackend());
        builder.ExitOnLastWindowClose = false;
        var endpointEntered = Signal();
        var endpointCancelled = Signal();
        var resourceEntered = Signal();
        var resourceCancelled = Signal();
        builder.Endpoints.Add("close-pending", SmokeJson.Default.Boolean, SmokeJson.Default.Boolean, async (_, context, token) =>
        {
            Require(context.WindowId == "stop-pending" && context.WebViewId == "stop-pending:main");
            endpointEntered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
            finally
            {
                if (token.IsCancellationRequested) endpointCancelled.TrySetResult();
                else endpointCancelled.TrySetException(new InvalidOperationException("The pending endpoint was not cancelled by application shutdown."));
            }
            return true;
        });
        builder.Permissions.AllowLocal("close-pending");
        var completed = false;
        Task? startup = null;
        DesktopSession? running = null;
        DesktopWindow? stoppedWindow = null;
        MacOSWindowHost? stoppedHost = null;
        CloseObserver? stoppedObserver = null;
        WindowCloseDeferral? stoppedDeferral = null;
        var stopRequests = 0;
        var stopFailures = 0;
        using var app = builder.Build();
        try
        {
            app.Run(session => { running = session; startup = CheckAll(session); return new ValueTask(startup); });
            (startup ?? throw new InvalidOperationException("The close fixture did not start.")).GetAwaiter().GetResult();
            Require(completed && running?.State == DesktopSessionState.Stopped && running.Windows.Count == 0
                && stoppedWindow is { IsClosed: true } && stoppedHost is { Handle: 0, HasCallbackRoot: false, PendingResourceCount: 0 }
                && stoppedObserver is { Count: 1 } && stopRequests == 1 && stopFailures == 0);
            stoppedDeferral!.Complete(); stoppedDeferral.Dispose();
            Require(stoppedObserver!.Count == 1);
        }
        finally
        {
            // App.Run has returned to its calling main thread. No stopped
            // dispatcher admission is needed to remove this exact observer.
            stoppedDeferral?.Dispose();
            stoppedObserver?.Dispose();
        }
        Console.WriteLine("PASS: AppKit native close veto, coalesced deferral, forced pending close and exactly one native close notification");
        Console.WriteLine("PASS: forced application shutdown terminates a live close deferral, endpoint and scheme request, closes once and releases native ownership");
        return 0;

        async Task CheckAll(DesktopSession session)
        {
            try
            {
                await Check(session, force: false);
                await Check(session, force: true);
                await CheckApplicationStop(session);
                completed = true;
            }
            finally { await session.StopAsync(); }
        }

        async Task CheckApplicationStop(DesktopSession session)
        {
            var window = stoppedWindow = await session.CreateWindowAsync(new WindowOptions { Id = "stop-pending", Visible = false, InitiallyFocused = false },
                new WebViewOptions { Context = new BrowserContextOptions { Ephemeral = true }, ResourceHandler = StopResource });
            stoppedHost = (MacOSWindowHost)window.Host;
            var handle = await session.Dispatcher.InvokeAsync(() => stoppedHost.Handle);
            stoppedObserver = await session.Dispatcher.InvokeAsync(() => new CloseObserver(handle));
            var deferred = Signal();
            window.Closing += (_, args) => { stopRequests++; stoppedDeferral = args.GetDeferral(); deferred.TrySetResult(); };
            window.CloseRequestFailed += (_, _) => stopFailures++;
            await Task.WhenAll(endpointEntered.Task, resourceEntered.Task).WaitAsync(TimeSpan.FromSeconds(10));
            await session.Dispatcher.InvokeAsync(() => { SendArgument(handle, Selector("performClose:"), 0); return true; });
            await deferred.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var pending = window.RequestCloseAsync().AsTask();
            await session.Dispatcher.InvokeAsync(() =>
            {
                Require(!pending.IsCompleted && !window.IsClosed && stoppedObserver.Count == 0 && stoppedHost.PendingResourceCount > 0);
                return true;
            });
            await session.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Require(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
            await Task.WhenAll(endpointCancelled.Task, resourceCancelled.Task).WaitAsync(TimeSpan.FromSeconds(10));
        }

        async ValueTask<ResourceResponse> StopResource(ResourceRequest request, CancellationToken token)
        {
            if (request.Uri.AbsolutePath == "/hold")
            {
                resourceEntered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
                finally
                {
                    if (token.IsCancellationRequested) resourceCancelled.TrySetResult();
                    else resourceCancelled.TrySetException(new InvalidOperationException("The pending scheme request was not cancelled by application shutdown."));
                }
                return new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty);
            }
            return new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("""
                <!doctype html><img src="netwiv://app/hold"><script>
                (async()=>{while(!this.__NETWIV_DESKTOP__)await new Promise(r=>setTimeout(r,5));
                this.__NETWIV_DESKTOP__.postMessage(JSON.stringify({version:1,type:'invoke',id:'held-close',endpoint:'close-pending',args:true}));})();
                </script>
                """));
        }
    }

    private static async Task Check(DesktopSession session, bool force)
    {
        var window = await session.CreateWindowAsync(new WindowOptions { Id = force ? "forced-close" : "deferred-close", Visible = false, InitiallyFocused = false },
            new WebViewOptions { Context = new BrowserContextOptions { Ephemeral = true }, Source = new Uri("about:blank") });
        var native = (MacOSWindowHost)window.Host;
        var handle = await session.Dispatcher.InvokeAsync(() => native.Handle);
        var observer = await session.Dispatcher.InvokeAsync(() => new CloseObserver(handle));
        var vetoSeen = Signal();
        var deferredSeen = Signal();
        WindowCloseDeferral? deferral = null;
        Task<bool>? veto = null;
        var requests = 0;
        var failures = 0;
        window.CloseRequestFailed += (_, _) => failures++;
        window.Closing += (_, args) =>
        {
            requests++;
            if (!force && requests == 1)
            {
                args.Cancel = true;
                veto = window.RequestCloseAsync().AsTask();
                vetoSeen.TrySetResult();
            }
            else { deferral = args.GetDeferral(); deferredSeen.TrySetResult(); }
        };
        try
        {
            await NativeRequest();
            if (!force)
            {
                await vetoSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Require(!await veto!.WaitAsync(TimeSpan.FromSeconds(10)));
                Require(!window.IsClosed && observer.Count == 0 && native.HasCallbackRoot);
                await window.SetTitleAsync("Veto preserved the owned native window");
                await NativeRequest();
            }
            await deferredSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var pending = window.RequestCloseAsync().AsTask();
            Require(ReferenceEquals(pending, window.RequestCloseAsync().AsTask()) && !pending.IsCompleted);
            await NativeRequest(); // Another native click must join the same outstanding decision.
            await session.Dispatcher.InvokeAsync(() => true);
            Require(requests == (force ? 1 : 2) && observer.Count == 0 && !window.IsClosed);
            if (force)
            {
                var first = window.CloseAsync().AsTask();
                var second = window.CloseAsync().AsTask();
                await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
                Require(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
                deferral!.Complete(); // Late completion cannot resurrect or close the owner again.
            }
            else
            {
                deferral!.Complete(); deferral.Dispose();
                Require(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            await window.CloseAsync();
            Require(await window.RequestCloseAsync());
            await session.Dispatcher.InvokeAsync(() =>
            {
                Require(window.IsClosed && native.Handle == 0 && !native.HasCallbackRoot && native.PendingResourceCount == 0
                    && observer.Count == 1 && failures == 0 && !session.TryGetWindow(window.Id, out _));
                return true;
            });
        }
        finally
        {
            deferral?.Dispose();
            await window.CloseAsync();
            await session.Dispatcher.InvokeAsync(() => { observer.Dispose(); return true; });
        }
        async Task NativeRequest() => await session.Dispatcher.InvokeAsync(() => { SendArgument(handle, Selector("performClose:"), 0); return true; });
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Require(bool condition) { if (!condition) throw new InvalidOperationException("Owned AppKit close assertion failed."); }

    // The exact NSWindow notification counts actual native close notifications independently
    // of the core's idempotent bookkeeping. This observer never enumerates windows.
    private sealed class CloseObserver : IDisposable
    {
        private static readonly Dictionary<nint, CloseObserver> Observers = [];
        private static nint observerClass;
        private nint instance;
        internal int Count;
        internal unsafe CloseObserver(nint window)
        {
            if (observerClass == 0)
            {
                observerClass = AllocateClass(GetClass("NSObject"), "NetWivOwnedCloseSmokeObserver", 0);
                Require(observerClass != 0 && AddMethod(observerClass, Selector("ownedClose:"), &Closed, "v@:@") != 0);
                RegisterClass(observerClass);
            }
            instance = Send(Send(observerClass, Selector("alloc")), Selector("init"));
            Require(instance != 0);
            Observers.Add(instance, this);
            var center = Send(GetClass("NSNotificationCenter"), Selector("defaultCenter"));
            var name = SendString(GetClass("NSString"), Selector("stringWithUTF8String:"), "NSWindowWillCloseNotification");
            AddObserver(center, Selector("addObserver:selector:name:object:"), instance, Selector("ownedClose:"), name, window);
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Closed(nint self, nint command, nint notification)
        { if (Observers.TryGetValue(self, out var owner)) owner.Count++; }
        public void Dispose()
        {
            if (instance == 0) return;
            var center = Send(GetClass("NSNotificationCenter"), Selector("defaultCenter"));
            SendArgument(center, Selector("removeObserver:"), instance);
            Observers.Remove(instance);
            Send(instance, Selector("release"));
            instance = 0;
        }
    }
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetClass(string name);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string name);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_allocateClassPair", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint AllocateClass(nint parent, string name, nuint size);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_registerClassPair")]
    private static partial void RegisterClass(nint type);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "class_addMethod", StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial byte AddMethod(nint type, nint selector, delegate* unmanaged[Cdecl]<nint, nint, nint, void> method, string encoding);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial nint Send(nint target, nint selector);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial void SendArgument(nint target, nint selector, nint argument);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint SendString(nint target, nint selector, string argument);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial void AddObserver(nint center, nint selector, nint observer, nint callback, nint name, nint window);
}
