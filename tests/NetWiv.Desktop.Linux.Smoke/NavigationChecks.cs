using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class NavigationChecks
{
    internal static void Run()
    {
        using var peer = new FailedPeer();
        var pages = new Pages();
        bool hookRemoved = false;
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        builder.Endpoints.Add("navigation-probe", SmokeJson.Default.String, SmokeJson.Default.String, (value, context, _) =>
        {
            string[] fields = value.Split('|');
            if (fields.Length != 4 || context.WindowId != "navigation" || context.Origin.Scheme != "netwiv"
                || context.Origin.Host != "app" || context.Origin.AbsolutePath != "/" + fields[1] + ".html"
                || fields[2].Length != 64 || fields[2].Any(character => !char.IsAsciiHexDigit(character))
                || fields[3] != context.DocumentEpoch
                || context.WebViewId != (fields[1] == "main" ? "navigation:main" : "navigation-child"))
                throw new InvalidOperationException("Navigation probe lost its exact native view/document source.");
            pages.Reports.Writer.TryWrite(new(fields[0], fields[1], fields[2], fields[3]));
            return ValueTask.FromResult(value);
        });
        builder.Permissions.AllowLocal("navigation-probe");
        using var app = builder.Build();
        Task work = Task.CompletedTask;
        try { app.Run(session => new ValueTask(work = Exercise(session))); }
        finally { work.GetAwaiter().GetResult(); }
        if (!hookRemoved || !backend.IsNativeStateReleased || LinuxWindow.CallbackRootCount != 0)
            throw new InvalidOperationException("Navigation failures retained native callbacks after shutdown.");
        Console.WriteLine("PASS: native navigation failure provenance, main/child recovery, initial failure closure and late response cleanup");

        async Task Exercise(DesktopSession session)
        {
            FailureObserver? observer = null;
            try
            {
                string? requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
                string display = await session.Dispatcher.InvokeAsync(SmokeNative.DisplayType);
                if (requested == "x11" && display != "GdkX11Display" || requested == "wayland" && display != "GdkWaylandDisplay")
                    throw new InvalidOperationException("Navigation did not use the requested native display backend.");
                var main = await session.CreateWindowAsync(new WindowOptions { Id = "navigation", Visible = false }, pages.Options("main"));
                Report firstMain = await Probe(main.WebView, "main", pages);
                var child = await main.CreateWebViewAsync("navigation-child", pages.Options("child"), new(0, 0, 300, 180));
                Report firstChild = await Probe(child, "child", pages);
                observer = await session.Dispatcher.InvokeAsync(() => new FailureObserver());
                foreach (var item in new[] { (main.WebView, "main", firstMain), (child, "child", firstChild) })
                {
                    var (view, name, before) = item;
                    DesktopWebView other = name == "main" ? child : main.WebView;
                    string otherName = name == "main" ? "child" : "main";
                    Report expected = await Probe(other, otherName, pages);
                    Uri failed = peer.Url(name);
                    await session.Dispatcher.InvokeAsync(() => { observer.Watch(main, name + ".html", failed); return true; });
                    CancellationToken previous = view.DocumentLifetime;
                    await view.NavigateAsync(failed);
                    await peer.Started(name).WaitAsync(TimeSpan.FromSeconds(10));
                    peer.Release(name);
                    Failure failure = await observer.ReadAsync(failed);
                    RequireTransportFailure(failure);
                    Report recovered = await Probe(view, name, pages, before.Epoch);
                    if (!previous.IsCancellationRequested || recovered.Nonce != before.Nonce)
                        throw new InvalidOperationException("Failed provisional navigation did not revoke and reactivate its surviving document.");
                    Report isolated = await Probe(other, otherName, pages);
                    if (isolated.Nonce != expected.Nonce || isolated.Epoch != expected.Epoch)
                        throw new InvalidOperationException("A view's failure changed another view's document authority.");
                }

                Uri initial = peer.Url("initial");
                var rejected = await session.CreateWindowAsync(new WindowOptions { Id = "initial-failure", Visible = false }, new WebViewOptions { Source = initial });
                await peer.Started("initial").WaitAsync(TimeSpan.FromSeconds(10));
                await session.Dispatcher.InvokeAsync(() => { observer.Watch(rejected, initial.AbsoluteUri, initial); return true; });
                peer.Release("initial");
                RequireTransportFailure(await observer.ReadAsync(initial));
                await Until(() => ValueTask.FromResult(rejected.IsClosed), "Initial navigation failure did not close its unauthenticated view.");
                if (session.Windows.Any(window => window.Id == "initial-failure")) throw new InvalidOperationException("Initial failure retained a managed native owner.");

                Uri held = new(session.LocalAssetBase, "held.html");
                await session.Dispatcher.InvokeAsync(() => { observer.Watch(main, "child.html", held); return true; });
                await child.NavigateAsync(held);
                await pages.HeldStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await child.CloseAsync();
                await pages.HeldCancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                int callbacks = observer.Count;
                pages.ReleaseHeld.TrySetResult();
                await pages.HeldReturned.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await session.Dispatcher.InvokeAsync(() => true);
                if (!child.IsClosed || observer.Count != callbacks)
                    throw new InvalidOperationException("A late response reached the closed view's failure callback.");
                await Probe(main.WebView, "main", pages);
                await main.CloseAsync();
                if (session.Windows.Count != 0) throw new InvalidOperationException("Navigation failure cleanup retained a window.");
                // Reproduce fault-time ordinary admission closure without a fatal
                // native callback: the owned signal hook still requires UI cleanup.
                backend.Dispatcher.CloseAdmission();
                bool admissionRejected = false;
                using (UiExecutionContext.Suppress())
                {
                    try { await session.Dispatcher.InvokeAsync(() => true); }
                    catch (InvalidOperationException) { admissionRejected = true; }
                }
                if (!admissionRejected) throw new InvalidOperationException("The fixture did not close ordinary UI admission.");
            }
            finally
            {
                pages.ReleaseHeld.TrySetResult();
                try
                {
                    if (observer is not null) await session.Dispatcher.InvokeSystemAsync(() => { observer.Dispose(); hookRemoved = true; return true; });
                }
                finally { await session.StopAsync(); }
            }
        }
    }

    private static void RequireTransportFailure(Failure failure)
    {
        // Depending on the network layer, an incomplete HTTP response reaches
        // WebKit as G_IO_ERROR_PARTIAL_INPUT or WebKit TRANSPORT/generic FAILED.
        bool transport = failure.Domain == webkit_network_error_quark() && failure.Code is 300 or 399;
        bool incomplete = failure.Domain == g_io_error_quark() && failure.Code == 34;
        if (failure.LoadEvent != 0 || !(transport || incomplete) || !failure.HasMessage || failure.Cancelled)
            throw new InvalidOperationException("The owned transport failure did not report the expected provisional native error"
                + $" (event={failure.LoadEvent}, domain={failure.DomainName}, code={failure.Code}, message={failure.HasMessage}, cancelled={failure.Cancelled}).");
    }

    private static async Task<Report> Probe(DesktopWebView view, string name, Pages pages, string? previousEpoch = null)
    {
        string tag = Guid.NewGuid().ToString("N");
        var deadline = Stopwatch.StartNew();
        do
        {
            try { await view.EvaluateAsync("void window.navigationProbe?.('" + tag + "');"); }
            catch (OperationCanceledException) when (!view.IsClosed) { }
            catch (InvalidOperationException error) when (!view.IsClosed && error.Message == "The WebView has no initialized document.") { }
            await Task.Delay(30);
            while (pages.Reports.Reader.TryRead(out Report? report))
                if (report.Tag == tag && report.Name == name && report.Epoch != previousEpoch) return report;
        } while (deadline.Elapsed < TimeSpan.FromSeconds(15));
        throw new TimeoutException("The surviving owned document bridge did not recover.");
    }

    private static async Task Until(Func<ValueTask<bool>> condition, string failure)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(10)) { if (await condition()) return; await Task.Delay(20); }
        throw new TimeoutException(failure);
    }

    private sealed record Report(string Tag, string Name, string Nonce, string Epoch);
    private sealed class LateBody(TaskCompletionSource disposed) : MemoryStream("<p>Late</p>"u8.ToArray())
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) disposed.TrySetResult();
        }
    }

    private sealed class Pages
    {
        internal readonly Channel<Report> Reports = Channel.CreateBounded<Report>(64);
        internal readonly TaskCompletionSource HeldStarted = Signal(), ReleaseHeld = Signal(), HeldReturned = Signal(), HeldCancelled = Signal();
        internal WebViewOptions Options(string name) => new() { LocalPath = name + ".html", ResourceHandler = Resource };
        private async ValueTask<ResourceResponse> Resource(ResourceRequest request, CancellationToken token)
        {
            if (request.Uri.AbsolutePath == "/netwiv-desktop.js") return new(200, "text/javascript", Fixtures.Sdk);
            if (Fixtures.Modules.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return new(200, "text/javascript", module);
            if (request.Uri.AbsolutePath == "/held.html")
            {
                using var registration = token.Register(() => HeldCancelled.TrySetResult());
                HeldStarted.TrySetResult();
                await ReleaseHeld.Task; // Intentionally late: native close owns request cancellation.
                var body = new LateBody(HeldReturned);
                return ResourceResponse.FromStream(200, "text/html", body, body.Length);
            }
            const string html = "<!doctype html><script type=module>import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';"
                + "window.navigationProbe=async tag=>{try{const c=await connectDesktopClient();try{await c.invoke(defineEndpoint('navigation-probe'),"
                + "tag+'|'+location.pathname.slice(1,-5)+'|'+window.__NETWIV_DOCUMENT_NONCE__+'|'+window.__NETWIV_DESKTOP__.epoch);}finally{c.dispose();}}catch{}};</script>";
            return new(200, "text/html", Encoding.UTF8.GetBytes(html), [new("Cache-Control", "no-store")]);
        }
    }

    private sealed record Failure(Uri Uri, int LoadEvent, uint Domain, string DomainName, int Code, bool HasMessage, bool Cancelled);
    // An emission hook sees the real error before the product handler consumes it.
    // Only exact owned views are observed; borrowed URI/GError data is copied in-frame.
    private sealed class FailureObserver : IDisposable
    {
        private readonly Dictionary<nint, Uri> views = [];
        private readonly Channel<Failure> failures = Channel.CreateBounded<Failure>(16);
        private readonly GCHandle root;
        private readonly uint signal;
        private readonly ulong hook;
        private Exception? callbackError;
        internal int Count { get; private set; }
        internal unsafe FailureObserver()
        {
            root = GCHandle.Alloc(this);
            signal = g_signal_lookup("load-failed", webkit_web_view_get_type());
            hook = g_signal_add_emission_hook(signal, 0, (nint)(delegate* unmanaged[Cdecl]<nint, uint, nint, nint, int>)&Observed, GCHandle.ToIntPtr(root), 0);
            if (hook == 0) { root.Free(); throw new InvalidOperationException("WebKit rejected the failure observation hook."); }
        }
        internal void Watch(DesktopWindow parent, string source, Uri expected)
        {
            nint container = gtk_bin_get_child(((INativeWindowHandle)parent.Host).Handle);
            nint list = gtk_container_get_children(container);
            try
            {
                for (nint link = list; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size))
                {
                    nint view = Marshal.ReadIntPtr(link);
                    if (g_type_check_instance_is_a(view, webkit_web_view_get_type()) == 0) continue;
                    string uri = Native.Utf8(Native.webkit_web_view_get_uri(view));
                    if (uri == source || new Uri(uri).AbsolutePath == "/" + source) { views[view] = expected; return; }
                }
            }
            finally { g_list_free(list); }
            throw new InvalidOperationException("The exact owned navigation view was not present.");
        }
        internal async Task<Failure> ReadAsync(Uri expected)
        {
            if (callbackError is not null) throw new InvalidOperationException("Native failure observation failed.", callbackError);
            Failure failure = await failures.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            if (failure.Uri != expected) throw new InvalidOperationException("A native error was delivered for a different owned URI.");
            return failure;
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe int Observed(nint hint, uint count, nint values, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var observer = (FailureObserver)GCHandle.FromIntPtr(data).Target!;
            try
            {
                if (count != 4 || !observer.views.TryGetValue(g_value_get_object(values), out Uri? expected)) return 1;
                int size = sizeof(Value);
                var uri = new Uri(Native.Utf8(g_value_get_string(values + 2 * size)));
                if (uri != expected) return 1;
                nint error = g_value_get_boxed(values + 3 * size);
                if (error == 0) throw new InvalidOperationException("WebKit omitted the native failure error.");
                Error native = *(Error*)error;
                bool cancelled = native.Domain == webkit_network_error_quark() && native.Code == 302
                    || native.Domain == g_io_error_quark() && native.Code == 19;
                observer.Count++;
                if (!observer.failures.Writer.TryWrite(new(uri, g_value_get_enum(values + size), native.Domain, Native.Utf8(g_quark_to_string(native.Domain)), native.Code, !string.IsNullOrEmpty(Native.Utf8(native.Message)), cancelled)))
                    throw new InvalidOperationException("Native failure observations exceeded the fixture bound.");
            }
            catch (Exception error) { observer.callbackError = error; observer.failures.Writer.TryComplete(error); }
            return 1;
        }
        public void Dispose() { g_signal_remove_emission_hook(signal, hook); views.Clear(); root.Free(); }
    }

    private sealed class FailedPeer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly ConcurrentDictionary<string, TaskCompletionSource> started = new(), released = new();
        private readonly Task work;
        private readonly string nonce = Guid.NewGuid().ToString("N");
        private readonly int port;
        internal FailedPeer() { listener.Start(); port = ((IPEndPoint)listener.LocalEndpoint).Port; work = Serve(); }
        internal Uri Url(string name) => new("http://127.0.0.1:" + port + "/" + nonce + "/" + name);
        internal Task Started(string name) => started.GetOrAdd(name, _ => Signal()).Task;
        internal void Release(string name) => released.GetOrAdd(name, _ => Signal()).TrySetResult();
        private async Task Serve()
        {
            try
            {
                while (true)
                {
                    using TcpClient client = await listener.AcceptTcpClientAsync(stop.Token);
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(20));
                    var stream = client.GetStream(); byte[] bytes = new byte[8192]; int used = 0;
                    while (used < bytes.Length)
                    {
                        int read = await stream.ReadAsync(bytes.AsMemory(used), deadline.Token);
                        if (read == 0) break;
                        used += read;
                        if (bytes.AsSpan(0, used).IndexOf("\r\n\r\n"u8) >= 0) break;
                    }
                    string path = Encoding.ASCII.GetString(bytes, 0, used).Split(' ', 3).ElementAtOrDefault(1) ?? "";
                    string prefix = "/" + nonce + "/";
                    if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    string name = path[prefix.Length..];
                    started.GetOrAdd(name, _ => Signal()).TrySetResult();
                    await released.GetOrAdd(name, _ => Signal()).Task.WaitAsync(deadline.Token);
                    // Close without an HTTP response: a real transport failure on our own peer.
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }
        public void Dispose() { stop.Cancel(); listener.Stop(); try { work.GetAwaiter().GetResult(); } finally { stop.Dispose(); } }
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    [StructLayout(LayoutKind.Sequential)] private struct Value { internal nuint Type; internal ulong First, Second; }
    [StructLayout(LayoutKind.Sequential)] private struct Error { internal uint Domain; internal int Code; internal nint Message; }
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
    [LibraryImport("libglib-2.0.so.0")] private static partial nint g_quark_to_string(uint quark);
    [LibraryImport("libgio-2.0.so.0")] private static partial uint g_io_error_quark();
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial uint webkit_network_error_quark();
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nuint webkit_web_view_get_type();
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial uint g_signal_lookup(string name, nuint type);
    [LibraryImport("libgobject-2.0.so.0")] private static partial ulong g_signal_add_emission_hook(uint signal, uint detail, nint callback, nint data, nint destroy);
    [LibraryImport("libgobject-2.0.so.0")] private static partial void g_signal_remove_emission_hook(uint signal, ulong hook);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_value_get_object(nint value);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_value_get_string(nint value);
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_value_get_enum(nint value);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_value_get_boxed(nint value);
}
