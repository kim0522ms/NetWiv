using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class EngineOptionsChecks
{
    internal static void Run()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Task? work = null;
        app.Run(session => { work = RunAndStopAsync(session); return new ValueTask(work); });
        (work ?? throw new InvalidOperationException("The engine options fixture did not start.")).GetAwaiter().GetResult();
        Require(backend.IsNativeStateReleased && LinuxWindow.CallbackRootCount == 0, "Engine options retained native owners after stop.");
        Console.WriteLine("PASS: GTK HTTP proxy routing, preferred language, ephemeral context isolation and request close cancellation");
    }

    // A full smoke process has already chosen the engine-default language. Exercise the
    // explicit-language subset in a fresh owned process rather than changing that policy.
    internal static void RunIsolated()
    {
        VerifyDefaultLanguagePolicy();
        Require(!string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase),
            "Engine option acceptance requires the published application executable.");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--engine-options");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("The owned engine options process did not start.");
        try
        {
            var executable = File.ResolveLinkTarget("/proc/" + child.Id + "/exe", returnFinalTarget: true)?.FullName;
            Require(executable == Path.GetFullPath(Environment.ProcessPath!), "The child is not the exact published application executable.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            child.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            Require(child.ExitCode == 0, "The owned engine options process failed.");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                Require(child.WaitForExit(5000), "The owned engine options process did not exit after termination.");
            }
        }
    }

    private static void VerifyDefaultLanguagePolicy()
    {
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Task? work = null;
        app.Run(session => { work = CheckAsync(session); return new ValueTask(work); });
        (work ?? throw new InvalidOperationException("The default-language fixture did not start.")).GetAwaiter().GetResult();
        Require(backend.IsNativeStateReleased && LinuxWindow.CallbackRootCount == 0, "The engine-default policy fixture retained native owners.");

        static async Task CheckAsync(DesktopSession session)
        {
            try
            {
                var window = await session.CreateWindowAsync(new() { Id = "engine-default", Visible = false }, new() { Source = new("about:blank") });
                try
                {
                    await session.CreateWindowAsync(new() { Id = "engine-conflict", Visible = false },
                        new() { Source = new("about:blank"), Context = new() { Language = "fr-FR" } });
                    throw new InvalidOperationException("A language override changed an engine-default process.");
                }
                catch (NotSupportedException) { }
                Require(!window.IsClosed && session.Windows.Count == 1, "A rejected default-language conflict changed a native owner.");
                await window.CloseAsync();
            }
            finally { await session.StopAsync(); }
        }
    }

    private static async Task RunAndStopAsync(DesktopSession session)
    {
        try { await RunAsync(session); }
        finally { await session.StopAsync(); }
    }

    internal static async Task RunAsync(DesktopSession session)
    {
        var display = await session.Dispatcher.InvokeAsync(SmokeNative.DisplayType);
        var requested = Environment.GetEnvironmentVariable("GDK_BACKEND");
        Require(display is "GdkX11Display" or "GdkWaylandDisplay"
            && (requested != "x11" || display == "GdkX11Display") && (requested != "wayland" || display == "GdkWaylandDisplay"),
            "GTK did not use the requested native display backend.");
        await using var network = new OwnedNetwork();
        var owned = new List<DesktopWindow>();
        var originalWindows = session.Windows.Count;
        // Proxy and storage remain per-context; WebKitGTK language is process-wide.
        var french = new BrowserContextOptions { ProfileId = "engine-options", Language = "fr-FR", Proxy = network.FirstProxy.Origin };
        var secondContext = french with { Proxy = network.SecondProxy.Origin };
        try
        {
            var first = await Create("first", french);
            Verify(await Report(first), "first", "fr-FR", "first", "");
            var second = await Create("second", secondContext);
            Verify(await Report(second), "second", "fr-FR", "second", "");
            var beforeConflict = session.Windows.Count;
            var rootsBeforeConflict = LinuxWindow.CallbackRootCount;
            await Rejected<NotSupportedException>("conflicting-language", secondContext with { Language = "de-DE" });
            await Rejected<NotSupportedException>("conflicting-default", secondContext with { Language = null });
            Require(session.Windows.Count == beforeConflict && LinuxWindow.CallbackRootCount == rootsBeforeConflict
                && !network.WasRequested("conflicting-language") && !network.WasRequested("conflicting-default"),
                "A conflicting process language allocated a live context or made a request.");
            var reused = await Create("reused", french);
            var identities = await session.Dispatcher.InvokeAsync(() =>
                (First: NativeContext(first), Second: NativeContext(second), Reused: NativeContext(reused)));
            Require(identities.First != identities.Second && identities.First == identities.Reused,
                "The engine did not preserve distinct options and identical-key native context identity.");
            var reusedReport = await Report(reused);
            var originalLanguage = await Evaluate(first, "this.navigator.language");
            await Evaluate(first, "this.__engineOptionsHeader='';fetch('/echo?slot=existing-first',{cache:'no-store'}).then(r=>r.json()).then(e=>{this.__engineOptionsHeader=JSON.stringify(e);});void 0;");
            string existingHeader = "";
            for (var attempt = 0; attempt < 300 && existingHeader.Length == 0; attempt++)
            {
                existingHeader = await Evaluate(first, "this.__engineOptionsHeader||''");
                if (existingHeader.Length == 0) await Task.Delay(25);
            }
            Require(existingHeader.Length != 0, "The existing context did not complete its HTTP language readback.");
            var originalEcho = JsonSerializer.Deserialize(existingHeader, EngineOptionsJson.Default.EngineOptionsEcho)!;
            Require(reusedReport.Language.Equals("fr-FR", StringComparison.OrdinalIgnoreCase)
                && originalLanguage.Equals("fr-FR", StringComparison.OrdinalIgnoreCase)
                && originalEcho.AcceptLanguage.StartsWith("fr-FR", StringComparison.OrdinalIgnoreCase),
                "Native contexts are distinct and the reused key selects its original native context, but language changed: existingNavigatorMatchesOriginal="
                + originalLanguage.Equals("fr-FR", StringComparison.OrdinalIgnoreCase) + ", existingHeaderMatchesOriginal="
                + originalEcho.AcceptLanguage.StartsWith("fr-FR", StringComparison.OrdinalIgnoreCase) + ", reusedNavigatorMatchesOtherFixtureLanguage="
                + reusedReport.Language.Equals("de-DE", StringComparison.OrdinalIgnoreCase));
            Verify(reusedReport, "reused", "fr-FR", "first", "first");
            Require(await Evaluate(second, "this.navigator.language+'|'+this.localStorage.getItem('engine-options')") == "fr-FR|second",
                "Changing another context changed the original language or storage.");
            Require(network.FirstProxy.Requests > 0 && network.SecondProxy.Requests > 0, "The browser bypassed an explicit owned proxy.");

            var before = session.Windows.Count;
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                await Rejected<OperationCanceledException>("cancelled", french, cancelled.Token);
            }
            await Rejected<NotSupportedException>("arguments", french with { AdditionalBrowserArguments = ["--netwiv-unsupported-webkit-argument"] });
            await Rejected<ArgumentException>("proxy", french with { Proxy = new Uri("ftp://127.0.0.1/") });
            await Rejected<ArgumentException>("language", french with { Language = "fr-FR\r\ninvalid" });
            Require(session.Windows.Count == before && !network.WasRequested("cancelled") && !network.WasRequested("arguments")
                && !network.WasRequested("proxy") && !network.WasRequested("language"), "Rejected options created a window or made a request.");

            var held = await Create("held", french, hold: true);
            await network.HoldStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await held.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            await network.HoldClosed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Require(held.IsClosed && !session.TryGetWindow(held.Id, out _), "Closing a pending network load retained the window.");
            Require(await Evaluate(reused, "this.navigator.language+'|'+this.localStorage.getItem('engine-options')") == "fr-FR|reused",
                "Closing a sibling load destroyed a shared live context.");
            network.ThrowIfFailed();
        }
        finally
        {
            foreach (var window in owned.AsEnumerable().Reverse()) await window.CloseAsync();
        }
        Require(session.Windows.Count == originalWindows, "The engine options fixture retained managed windows.");
        await Rejected<NotSupportedException>("after-last-close", french with { Language = null });

        async Task<DesktopWindow> Create(string slot, BrowserContextOptions context, bool hold = false)
        {
            var window = await session.CreateWindowAsync(new WindowOptions
            { Id = "engine-options-" + slot, Title = "Synthetic engine options", Width = 260, Height = 160, Visible = false },
                new WebViewOptions { Context = context, Source = network.Target(slot, hold) });
            owned.Add(window);
            return window;
        }

        async Task Rejected<T>(string slot, BrowserContextOptions context, CancellationToken beforeAdmission = default) where T : Exception
        {
            DesktopWindow? unexpected = null;
            try
            {
                unexpected = await session.CreateWindowAsync(new WindowOptions { Id = "engine-options-" + slot, Visible = false },
                    new WebViewOptions { Context = context, Source = network.Target(slot) }, beforeAdmission);
            }
            catch (T) { return; }
            finally { if (unexpected is not null) await unexpected.CloseAsync(); }
            throw new InvalidOperationException("The engine accepted unsupported or cancelled options.");
        }

        async Task<EngineOptionsReport> Report(DesktopWindow window)
        {
            for (var attempt = 0; attempt < 300; attempt++)
            {
                network.ThrowIfFailed();
                var text = await Evaluate(window, "this.__engineOptionsFailure?'failure':(this.__engineOptionsReport||'')");
                if (text == "failure") throw new InvalidOperationException("The owned network page failed its script.");
                if (text.Length != 0) return JsonSerializer.Deserialize(text, EngineOptionsJson.Default.EngineOptionsReport)
                    ?? throw new InvalidOperationException("The owned network page returned no report.");
                await Task.Delay(25);
            }
            throw new TimeoutException("The owned network page did not report engine options.");
        }

        async Task<string> Evaluate(DesktopWindow window, string script)
        {
            var pending = await session.Dispatcher.InvokeAsync(() => ((LinuxWindow)window.Host).EvaluateOnUi(script));
            return await pending.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static void Verify(EngineOptionsReport report, string slot, string language, string proxy, string previous)
    {
        Require(report.Slot == slot && report.Language.Equals(language, StringComparison.OrdinalIgnoreCase)
            && report.Languages.Length != 0 && report.Languages[0].Equals(language, StringComparison.OrdinalIgnoreCase),
            "Preferred language was not applied to the browser document: slot=" + slot
                + ", languageMatches=" + report.Language.Equals(language, StringComparison.OrdinalIgnoreCase)
                + ", languagesMatch=" + (report.Languages.Length != 0 && report.Languages[0].Equals(language, StringComparison.OrdinalIgnoreCase))
                + ", matchesOtherFixtureLanguage=" + report.Language.Equals(language == "fr-FR" ? "de-DE" : "fr-FR", StringComparison.OrdinalIgnoreCase)
                + ", headerMatches=" + report.Echo.AcceptLanguage.Split(',')[0].Split(';')[0].Trim().Equals(language, StringComparison.OrdinalIgnoreCase)
                + ", proxyMatches=" + (report.Echo.Proxy == proxy));
        Require(report.Echo.Proxy == proxy && report.Echo.AcceptLanguage.Split(',')[0].Split(';')[0].Trim().Equals(language, StringComparison.OrdinalIgnoreCase),
            "HTTP routing or Accept-Language did not match the selected context.");
        Require(report.PreviousLocal == previous && report.PreviousCookie == previous
            && report.Echo.Cookie.Split(';').Any(value => value.Trim() == "engine-options=" + slot),
            "Equal context keys did not share storage or distinct option keys leaked storage.");
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private static nint NativeContext(DesktopWindow window)
    {
        var overlay = gtk_bin_get_child(((INativeWindowHandle)window.Host).Handle);
        var children = gtk_container_get_children(overlay);
        try
        {
            Require(children != 0, "The native window contains no browser.");
            var view = Marshal.ReadIntPtr(children);
            Require(g_type_check_instance_is_a(view, webkit_web_view_get_type()) != 0, "The native child is not a WebKit view.");
            return webkit_web_view_get_context(view);
        }
        finally { g_list_free(children); }
    }
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nuint webkit_web_view_get_type();
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nint webkit_web_view_get_context(nint view);

    // Only synthetic HTTP over three loopback listeners. No external host resolution or forwarding.
    private sealed class OwnedNetwork : IAsyncDisposable
    {
        private readonly HttpServer target;
        private readonly ConcurrentDictionary<string, byte> requested = new(StringComparer.Ordinal);
        internal readonly TaskCompletionSource HoldStarted = Signal(), HoldClosed = Signal();
        internal Proxy FirstProxy { get; }
        internal Proxy SecondProxy { get; }
        internal OwnedNetwork()
        {
            target = new HttpServer(ServeTarget);
            FirstProxy = new Proxy("first", target.Origin);
            SecondProxy = new Proxy("second", target.Origin);
        }
        internal Uri Target(string slot, bool hold = false) => new(target.Origin, (hold ? "hold" : "probe") + "?slot=" + slot);
        internal bool WasRequested(string slot) => requested.ContainsKey(slot);
        internal void ThrowIfFailed() { target.ThrowIfFailed(); FirstProxy.ThrowIfFailed(); SecondProxy.ThrowIfFailed(); }

        private async Task ServeTarget(NetworkStream stream, HttpRequest request, CancellationToken cancellation)
        {
            var uri = new Uri(target.Origin, request.Target);
            var slot = uri.Query.StartsWith("?slot=", StringComparison.Ordinal) ? uri.Query[6..] : "";
            if (slot.Length != 0) requested.TryAdd(slot, 0);
            if (uri.AbsolutePath == "/hold")
            {
                HoldStarted.TrySetResult();
                try
                {
                    var read = await stream.ReadAsync(new byte[1], cancellation);
                    Require(read == 0, "A held GET unexpectedly supplied a body.");
                    HoldClosed.TrySetResult();
                }
                catch (IOException) when (!cancellation.IsCancellationRequested) { HoldClosed.TrySetResult(); }
                return;
            }
            if (uri.AbsolutePath == "/probe") { await Reply(stream, "text/html", Page, cancellation); return; }
            if (uri.AbsolutePath == "/echo")
            {
                var echo = new EngineOptionsEcho(request.Header("Accept-Language"), request.Header("X-NetWiv-Test-Proxy"), request.Header("Cookie"));
                await Reply(stream, "application/json", JsonSerializer.Serialize(echo, EngineOptionsJson.Default.EngineOptionsEcho), cancellation);
                return;
            }
            await Reply(stream, "text/plain", "", cancellation);
        }

        public async ValueTask DisposeAsync()
        {
            await FirstProxy.DisposeAsync(); await SecondProxy.DisposeAsync(); await target.DisposeAsync();
        }
        private const string Page = """
            <!doctype html><meta charset="utf-8"><script>
            (async()=>{
              const slot=new URL(location.href).searchParams.get('slot');
              const previousLocal=localStorage.getItem('engine-options')||'';
              const previousCookie=(document.cookie.split(';').map(v=>v.trim()).find(v=>v.startsWith('engine-options='))||'').slice('engine-options='.length);
              localStorage.setItem('engine-options',slot);
              document.cookie='engine-options='+slot+'; Path=/; SameSite=Lax';
              const response=await fetch('/echo?slot='+encodeURIComponent(slot),{cache:'no-store'});
              if(!response.ok)throw new Error('owned HTTP response failed');
              this.__engineOptionsReport=JSON.stringify({Slot:slot,Language:navigator.language,Languages:[...navigator.languages],
                PreviousLocal:previousLocal,PreviousCookie:previousCookie,Echo:await response.json()});
            })().catch(()=>{this.__engineOptionsFailure=true;});
            </script>
            """;
    }

    private sealed class Proxy : IAsyncDisposable
    {
        private readonly HttpServer server;
        private readonly Uri target;
        private readonly string marker;
        private int requests;
        internal int Requests => Volatile.Read(ref requests);
        internal Uri Origin => server.Origin;
        internal Proxy(string marker, Uri target) { this.marker = marker; this.target = target; server = new HttpServer(Forward); }
        internal void ThrowIfFailed() => server.ThrowIfFailed();
        private async Task Forward(NetworkStream downstream, HttpRequest request, CancellationToken lifetime)
        {
            Require(Uri.TryCreate(request.Target, UriKind.Absolute, out var uri) && uri.Scheme == "http" && uri.Host == target.Host
                && uri.Port == target.Port && uri.UserInfo.Length == 0, "The proxy received an unexpected destination.");
            Interlocked.Increment(ref requests);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            using var upstream = new TcpClient(AddressFamily.InterNetwork);
            await upstream.ConnectAsync(IPAddress.Loopback, target.Port, cancellation.Token);
            var output = upstream.GetStream();
            var headers = "GET " + uri!.PathAndQuery + " HTTP/1.1\r\nHost: " + target.Authority
                + "\r\nAccept-Language: " + request.Header("Accept-Language") + "\r\nCookie: " + request.Header("Cookie")
                + "\r\nX-NetWiv-Test-Proxy: " + marker + "\r\nConnection: close\r\n\r\n";
            await output.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellation.Token);
            var closed = WatchPeer();
            try { await output.CopyToAsync(downstream, cancellation.Token); }
            catch (IOException) when (cancellation.IsCancellationRequested) { }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            finally { cancellation.Cancel(); await closed; }

            async Task WatchPeer()
            {
                try { _ = await downstream.ReadAsync(new byte[1], cancellation.Token); }
                catch (IOException) { }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                finally { cancellation.Cancel(); }
            }
        }
        public ValueTask DisposeAsync() => server.DisposeAsync();
    }

    private sealed class HttpServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource lifetime = new();
        private readonly Func<NetworkStream, HttpRequest, CancellationToken, Task> handler;
        private readonly List<TcpClient> clients = [];
        private readonly List<Task> operations = [];
        private readonly Task accepting;
        private Exception? failure;
        internal Uri Origin { get; }
        internal HttpServer(Func<NetworkStream, HttpRequest, CancellationToken, Task> handler)
        {
            this.handler = handler; listener.Start();
            Origin = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/");
            accepting = Accept();
        }
        internal void ThrowIfFailed()
        {
            if (Volatile.Read(ref failure) is { } error) throw new InvalidOperationException("The owned loopback server failed.", error);
        }
        private async Task Accept()
        {
            try
            {
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(lifetime.Token);
                    lock (clients)
                    {
                        if (clients.Count >= 64) { client.Dispose(); throw new InvalidOperationException("The bounded HTTP fixture received too many connections."); }
                        clients.Add(client); operations.Add(Serve(client));
                    }
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (lifetime.IsCancellationRequested) { }
            catch (SocketException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) { Interlocked.CompareExchange(ref failure, error, null); }
        }
        private async Task Serve(TcpClient client)
        {
            using (client)
            try
            {
                var stream = client.GetStream();
                var request = await HttpRequest.Read(stream, lifetime.Token);
                await handler(stream, request, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (lifetime.IsCancellationRequested) { }
            // Browser preconnections and cancelled navigations may close without a response.
            // Required responses and the held-load disconnect are asserted by the caller.
            catch (IOException) { }
            catch (Exception error) { Interlocked.CompareExchange(ref failure, error, null); }
        }
        public async ValueTask DisposeAsync()
        {
            lifetime.Cancel(); listener.Stop();
            await accepting;
            Task[] pending;
            lock (clients) { foreach (var client in clients) client.Dispose(); pending = operations.ToArray(); }
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5));
            lifetime.Dispose();
        }
    }

    private sealed record HttpRequest(string Target, Dictionary<string, string> Headers)
    {
        internal string Header(string name) => Headers.GetValueOrDefault(name, "");
        internal static async Task<HttpRequest> Read(NetworkStream stream, CancellationToken cancellation)
        {
            var bytes = new byte[16 * 1024]; var count = 0;
            while (count < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(count, Math.Min(1024, bytes.Length - count)), cancellation);
                if (read == 0) throw new IOException("The HTTP request ended before its headers.");
                count += read;
                var end = HeaderEnd(bytes, count);
                if (end < 0) continue;
                Require(end == count, "The HTTP fixture accepts one bodyless request per connection.");
                var lines = Encoding.ASCII.GetString(bytes, 0, end - 4).Split("\r\n", StringSplitOptions.None);
                var first = lines[0].Split(' ');
                Require(first.Length == 3 && first[0] == "GET" && first[2] is "HTTP/1.1" or "HTTP/1.0", "Unexpected HTTP request method.");
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in lines.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    Require(colon > 0 && headers.TryAdd(line[..colon], line[(colon + 1)..].Trim()), "Malformed or duplicate HTTP request header.");
                }
                Require(!headers.ContainsKey("Transfer-Encoding") && (!headers.TryGetValue("Content-Length", out var length) || length == "0"), "The HTTP fixture accepts no request body.");
                return new(first[1], headers);
            }
            throw new InvalidOperationException("The HTTP fixture request header limit was exceeded.");
        }
        private static int HeaderEnd(byte[] bytes, int count)
        {
            for (var index = 3; index < count; index++)
                if (bytes[index - 3] == 13 && bytes[index - 2] == 10 && bytes[index - 1] == 13 && bytes[index] == 10) return index + 1;
            return -1;
        }
    }

    private static async Task Reply(NetworkStream stream, string contentType, string body, CancellationToken cancellation)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var headers = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: " + contentType + "; charset=utf-8\r\nContent-Length: " + bytes.Length
            + "\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers, cancellation); await stream.WriteAsync(bytes, cancellation);
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed record EngineOptionsEcho(string AcceptLanguage, string Proxy, string Cookie);
internal sealed record EngineOptionsReport(string Slot, string Language, string[] Languages, string PreviousLocal, string PreviousCookie, EngineOptionsEcho Echo);
[JsonSerializable(typeof(EngineOptionsEcho))]
[JsonSerializable(typeof(EngineOptionsReport))]
internal partial class EngineOptionsJson : JsonSerializerContext;
