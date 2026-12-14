using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Components;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.Blazor;

internal static class TransportSecurityTests
{
    internal static async Task RunAsync()
    {
        await using var services = new ServiceCollection().AddNetWivDesktopBlazor().AddSingleton(new ProbeState())
            .AddScoped<ScopedProbe>().BuildServiceProvider();
        var backend = new ModelBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        await using var host = new BlazorDesktopHost(builder, services);
        using var application = builder.Build();
        application.Run(async session =>
        {
            try
            {
                var options = new BlazorWindowOptions(AssetBundle.FromFiles([new("index.html", "<div id=app></div>"u8.ToArray())]));
                options.AddRoot<ProbeComponent>("#app");
                var missing = new BlazorWindowOptions(options.Assets) { HostPage = "missing.html" };
                missing.AddRoot<ProbeComponent>("#app");
                try
                {
                    await host.CreateWindowAsync(session, new WindowOptions(), missing);
                    throw new InvalidOperationException("A missing Blazor host page started a native window.");
                }
                catch (FileNotFoundException) { }
                if (backend.Options is not null) throw new InvalidOperationException("Host page validation occurred after native creation.");
                var window = await host.CreateWindowAsync(session, new WindowOptions { Id = "main" }, options);
                foreach (string path in new[] { "_framework/blazor.webview.js", "_framework/blazor.modules.json", "_netwiv/blazor.js", "_netwiv/desktop.js", "_netwiv/netwiv-desktop/index.js", "_netwiv/netwiv-desktop/streams.js" })
                {
                    var resource = await backend.Options!.ResourceHandler!(new ResourceRequest(new Uri(ModelBackend.Origin, path), "GET", [], ReadOnlyMemory<byte>.Empty), CancellationToken.None);
                    if (resource.Status != 200 || resource.Body.Length == 0) throw new InvalidOperationException("A required Blazor framework or IPC asset was not served.");
                }
                var foreign = await backend.Options!.ResourceHandler!(new ResourceRequest(new Uri("https://foreign.invalid/_framework/blazor.webview.js"), "GET", [], ReadOnlyMemory<byte>.Empty), CancellationToken.None);
                if (foreign.Status != 403) throw new InvalidOperationException("A foreign origin received Blazor resources.");
                var mainCallbacks = backend.Callbacks!;
                var activation = await session.Dispatcher.InvokeAsync(() => mainCallbacks.CommitDocument(ModelBackend.Origin, "main-nonce"));
                var main = new EndpointContext("main", ModelBackend.Origin, activation.Epoch)
                { WebViewId = window.WebViewId, DocumentLifetime = window.DocumentLifetime };
                var child = main with { WebViewId = "unregistered" };
                await using (var stolen = host.Messages("", child, CancellationToken.None).GetAsyncEnumerator())
                    await RejectAsync(async () => await stolen.MoveNextAsync());
                var mainAssets = backend.Options.ResourceHandler!;
                try
                {
                    await host.CreateWindowAsync(session, new WindowOptions { Id = main.WindowId }, options);
                    throw new InvalidOperationException("Duplicate Blazor window ID was accepted.");
                }
                catch (ArgumentException) { }
                var other = await host.CreateWindowAsync(session, new WindowOptions { Id = "other" }, options);
                var otherActivation = await session.Dispatcher.InvokeAsync(() => backend.Callbacks!.CommitDocument(ModelBackend.Origin, "other-nonce"));
                var otherContext = new EndpointContext(other.Id, ModelBackend.Origin, otherActivation.Epoch)
                { DocumentLifetime = other.DocumentLifetime };
                var otherAssets = backend.Options.ResourceHandler!;
                var request = new ResourceRequest(ModelBackend.Origin, "GET", [], default);
                await using (var otherStream = host.Messages("", otherContext, CancellationToken.None).GetAsyncEnumerator())
                {
                    if (!await otherStream.MoveNextAsync()) throw new InvalidOperationException("Second renderer did not connect.");
                    foreach (var mixed in new[] { main with { WebViewId = other.WebViewId },
                        otherContext with { WindowId = main.WindowId }, main with { DocumentLifetime = other.DocumentLifetime },
                        main with { DocumentEpoch = otherContext.DocumentEpoch }, main with { Origin = new Uri("https://foreign.invalid/") } })
                    {
                        await using var rejected = host.Messages("", mixed, CancellationToken.None).GetAsyncEnumerator();
                        await RejectAsync(async () => await rejected.MoveNextAsync());
                        await RejectAsync(async () => await host.ReceiveAsync("", mixed, CancellationToken.None));
                    }
                    await other.CloseAsync();
                    if ((await otherAssets(request, default)).Status != 410 || (await mainAssets(request, default)).Status != 200)
                        throw new InvalidOperationException("Blazor asset handling outlived its view or affected another window.");
                }
                using var cancellation = new CancellationTokenSource();
                await using (var stream = host.Messages("", main, cancellation.Token).GetAsyncEnumerator())
                {
                    if (!await stream.MoveNextAsync() || stream.Current != "netwiv:blazor-ready")
                        throw new InvalidOperationException("The primary Blazor transport did not connect.");
                    const string attach = "__bwv:[\"AttachPage\",\"https://netwiv.localhost/\",\"https://netwiv.localhost/\"]";
                    await RejectAsync(async () => await host.ReceiveAsync(attach, child, CancellationToken.None));
                    using var otherDocument = new CancellationTokenSource();
                    await RejectAsync(async () => await host.ReceiveAsync(attach, main with { DocumentLifetime = otherDocument.Token }, CancellationToken.None));
                    await host.ReceiveAsync(attach, main, CancellationToken.None);
                    var oldRoot = await services.GetRequiredService<ProbeState>().Root.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    using var releaseCancellation = new ManualResetEventSlim();
                    var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    // Callbacks execute in reverse registration order. Hold CancelAsync before
                    // the stream's earlier retirement callback can change the old Active flag.
                    using var blocker = cancellation.Token.Register(() =>
                    {
                        cancellationEntered.TrySetResult();
                        if (!releaseCancellation.Wait(TimeSpan.FromSeconds(10)))
                            throw new TimeoutException("The delayed cancellation callback was not released.");
                    });
                    Task cancelWork = cancellation.CancelAsync();
                    try
                    {
                        await cancellationEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                        var nextActivation = await session.Dispatcher.InvokeAsync(() => mainCallbacks.CommitDocument(ModelBackend.Origin, "next-nonce"));
                        var next = main with { DocumentEpoch = nextActivation.Epoch, DocumentLifetime = window.DocumentLifetime };
                        using var nextCancellation = new CancellationTokenSource();
                        await using var nextStream = host.Messages("", next, nextCancellation.Token).GetAsyncEnumerator();
                        if (!await nextStream.MoveNextAsync() || nextStream.Current != "netwiv:blazor-ready")
                            throw new InvalidOperationException("Delayed old cancellation blocked the new document stream.");
                        await oldRoot.Lifetime.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
                        await using (var duplicate = host.Messages("", next, CancellationToken.None).GetAsyncEnumerator())
                            await RejectAsync(async () => await duplicate.MoveNextAsync());
                        releaseCancellation.Set();
                        await cancelWork.WaitAsync(TimeSpan.FromSeconds(3));
                        await stream.DisposeAsync();
                        await RejectAsync(async () => await host.ReceiveAsync(attach, main, CancellationToken.None));
                        // The retired iterator's finally must not detach the replacement renderer.
                        await host.ReceiveAsync(attach, next, CancellationToken.None);
                        nextCancellation.Cancel();
                    }
                    finally
                    {
                        releaseCancellation.Set();
                        await cancelWork.WaitAsync(TimeSpan.FromSeconds(3));
                    }
                }
                await window.CloseAsync();
                // Registration removal must also work before asynchronous lifetime subscribers run.
                var replacement = await host.CreateWindowAsync(session, new WindowOptions { Id = "main" }, options);
                await replacement.CloseAsync();
            }
            finally { await session.StopAsync(); }
        });
    }

    internal static async Task NavigationFailuresAsync()
    {
        await using var services = new ServiceCollection().AddNetWivDesktopBlazor().BuildServiceProvider();
        foreach (Exception expected in new Exception[] {
            new IOException("Expected asynchronous backend navigation failure."),
            new InvalidOperationException("Expected dispatcher admission failure."),
            new OperationCanceledException("Cancellation while the document is still current.") })
        {
            var builder = DesktopApplication.CreateBuilder(new ModelBackend());
            var host = new BlazorDesktopHost(builder, services);
            using var application = builder.Build();
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool synchronous = expected is InvalidOperationException;
            await using var renderer = new BlazorRenderer(services, Dispatcher.CreateDefault(), ModelBackend.Origin,
                "index.html", _ => { }, _ => synchronous ? throw expected : pending.Task, host.ReportFailure, () => true);
            renderer.Navigate("index.html");
            if (!synchronous)
            {
                if (host.Failure.IsCompleted) throw new InvalidOperationException("Navigation failed before its asynchronous result.");
                pending.SetException(expected);
            }
            if (!ReferenceEquals(expected, await host.Failure.WaitAsync(TimeSpan.FromSeconds(3))))
                throw new InvalidOperationException("The host lost the original navigation failure.");
            try { await host.DisposeAsync(); throw new InvalidOperationException("The host did not surface its navigation failure during disposal."); }
            catch (InvalidOperationException error) when (ReferenceEquals(error.InnerException, expected)) { }
        }

        var cancellationBuilder = DesktopApplication.CreateBuilder(new ModelBackend());
        await using var cancellationHost = new BlazorDesktopHost(cancellationBuilder, services);
        using var cancellationApplication = cancellationBuilder.Build();
        var navigation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedRetirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool current = true;
        await using var stale = new BlazorRenderer(services, Dispatcher.CreateDefault(), ModelBackend.Origin,
            "index.html", _ => { }, _ => navigation.Task, cancellationHost.ReportFailure,
            () => { checkedRetirement.TrySetResult(); return current; });
        stale.Navigate("index.html");
        current = false;
        navigation.SetCanceled();
        await checkedRetirement.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (cancellationHost.Failure.IsCompleted) throw new InvalidOperationException("Expected stale navigation cancellation faulted the host.");
    }

    private static async Task RejectAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("A document reached a Blazor renderer it does not own.");
    }

    // Exercises adapter admission and native callback lifetimes only; native rendering is the sample --smoke gate.
    private sealed class ModelBackend : IDesktopBackend, IDisposable
    {
        internal static readonly Uri Origin = new("https://netwiv.localhost/");
        private readonly AutoResetEvent wake = new(false);
        private volatile bool stopped;
        internal WebViewCallbacks? Callbacks { get; private set; }
        internal WebViewOptions? Options { get; private set; }
        public void Run(DesktopBackendContext context)
        {
            var dispatcher = new QueuedUiDispatcher(() => wake.Set());
            context.Start(dispatcher, Origin);
            while (!stopped)
            {
                dispatcher.Drain();
                if (!stopped && !wake.WaitOne(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("Missing dispatcher wake or stop.");
            }
        }
        public void RequestStop() { stopped = true; wake.Set(); }
        public void Dispose() => wake.Dispose();
        public ValueTask<IWindowHost> CreateWindowAsync(WindowOptions window, WebViewOptions webView, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default)
        {
            Callbacks = callbacks;
            Options = webView;
            return ValueTask.FromResult<IWindowHost>(new ModelWindow(callbacks));
        }
    }

    private sealed class ModelWindow(WebViewCallbacks callbacks) : IWindowHost, IWebViewHost
    {
        public IWebViewHost WebView => this;
        public ValueTask CloseAsync() { callbacks.Closed(); return ValueTask.CompletedTask; }
        public ValueTask SetTitleAsync(string title) => ValueTask.CompletedTask;
        public ValueTask SetBoundsAsync(int width, int height) => ValueTask.CompletedTask;
        public ValueTask ShowAsync() => ValueTask.CompletedTask;
        public ValueTask FocusAsync() => ValueTask.CompletedTask;
        public ValueTask NavigateAsync(Uri destination) => ValueTask.CompletedTask;
        public ValueTask EvaluateAsync(string script) => ValueTask.CompletedTask;
        public ValueTask EvaluateDocumentAsync(string expectedDocumentNonce, string script) => ValueTask.CompletedTask;
    }
}
