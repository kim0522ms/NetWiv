using System.Runtime.CompilerServices;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using NetWiv.Desktop.Assets;

namespace NetWiv.Desktop.Blazor;

/// <summary>Registers explicit local Blazor endpoints and owns document-scoped Microsoft renderers.</summary>
/// <remarks>Dispose after closing the application's windows. The service provider stays caller-owned.</remarks>
public sealed class BlazorDesktopHost : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly IServiceProvider services;
    private readonly Dictionary<string, Window> windows = new(StringComparer.Ordinal);
    private readonly List<Task> cleanup = [];
    private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AssetBundle framework;
    private bool disposed;
    private Task? disposal;

    public BlazorDesktopHost(DesktopApplicationBuilder builder, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(services);
        if (!RuntimeFeature.IsDynamicCodeSupported)
            throw new PlatformNotSupportedException("The Microsoft Blazor WebView renderer requires a managed runtime. NativeAOT is unsupported.");
        foreach (var assembly in new[] { typeof(Microsoft.AspNetCore.Components.WebView.WebViewManager).Assembly,
            typeof(ComponentBase).Assembly, typeof(Microsoft.JSInterop.JSRuntime).Assembly })
            if (assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] != "8.0.32")
                throw new NotSupportedException("NetWiv.Desktop.Blazor requires Microsoft Blazor WebView, Components and JSInterop 8.0.32.");
        this.services = services;
        framework = CreateFrameworkAssets();
        builder.Endpoints.Add("blazor.receive", BlazorJson.Default.String, BlazorJson.Default.String, ReceiveAsync);
        builder.Endpoints.AddStream("blazor.messages", BlazorJson.Default.String, BlazorJson.Default.String, Messages);
        builder.Permissions.AllowLocal("blazor.receive");
        builder.Permissions.AllowLocal("blazor.messages");
    }

    /// <summary>First renderer/cleanup failure. Native applications can observe this while running.</summary>
    public Task<Exception> Failure => failure.Task;

    public async ValueTask<DesktopWindow> CreateWindowAsync(DesktopSession session, WindowOptions window,
        BlazorWindowOptions blazor, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(blazor);
        var entry = new Window(session.LocalAssetBase, blazor.Snapshot());
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (windows.TryGetValue(window.Id, out var previous) && previous.Native.Task.IsCompletedSuccessfully
                && previous.Native.Task.Result.IsClosed) RemoveWindow(window.Id, previous);
            if (!windows.TryAdd(window.Id, entry)) throw new ArgumentException("The Blazor window ID is already registered.", nameof(window));
        }
        try
        {
            var native = await session.CreateWindowAsync(window, new WebViewOptions
            {
                LocalPath = entry.Options.HostPage,
                DevTools = entry.Options.DevTools,
                ResourceHandler = (request, cancellation) => HandleResourceAsync(entry, request, cancellation)
            }, beforeAdmission).ConfigureAwait(false);
            entry.Native.TrySetResult(native);
            bool accepted;
            lock (gate) accepted = !disposed && windows.TryGetValue(window.Id, out var current) && ReferenceEquals(current, entry);
            if (!accepted)
            {
                await native.CloseAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(BlazorDesktopHost));
            }
            entry.Lifetime = native.Lifetime.Register(() => RemoveWindow(window.Id, entry));
            return native;
        }
        catch (Exception error)
        {
            entry.Native.TrySetException(error);
            lock (gate)
                if (windows.TryGetValue(window.Id, out var current) && ReferenceEquals(current, entry)) windows.Remove(window.Id);
            Retire(entry);
            throw;
        }
    }

    private ValueTask<ResourceResponse> HandleResourceAsync(Window window, ResourceRequest request, CancellationToken cancellation)
    {
        if (!BlazorRenderer.SameOrigin(window.Origin, request.Uri))
            return ValueTask.FromResult(new ResourceResponse(403, "text/plain", "Forbidden"u8.ToArray()));
        if (request.Uri.AbsolutePath.StartsWith("/_framework/", StringComparison.Ordinal)
            || request.Uri.AbsolutePath.StartsWith("/_netwiv/", StringComparison.Ordinal))
            return framework.HandleAsync(request, cancellation);
        return HandleAppResourceAsync(window, request, cancellation);
    }

    private static async ValueTask<ResourceResponse> HandleAppResourceAsync(Window window, ResourceRequest request, CancellationToken cancellation)
    {
        var response = await window.Options.Assets.HandleAsync(request, cancellation).ConfigureAwait(false);
        // Only extensionless local client routes fall back to the explicitly chosen host page.
        if (response.Status == 404 && request.Method is "GET" or "HEAD" && !Path.HasExtension(request.Uri.AbsolutePath))
            return await window.Options.Assets.HandleAsync(request with { Uri = new Uri(window.Origin, window.Options.HostPage) }, cancellation).ConfigureAwait(false);
        return response;
    }

    internal ValueTask<string> ReceiveAsync(string message, EndpointContext context, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        RendererSession renderer;
        Window owner;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!windows.TryGetValue(context.WindowId, out var window) || window.Renderer is not { } current
                || context.WebViewId != DesktopWindow.GetPrimaryWebViewId(context.WindowId) || current.DocumentLifetime != context.DocumentLifetime
                || current.Epoch != context.DocumentEpoch || !current.Active || !BlazorRenderer.SameOrigin(window.Origin, context.Origin))
                throw new InvalidOperationException("Connect this document's Blazor message stream first.");
            renderer = current;
            owner = window;
        }
        return ReceiveCoreAsync(owner, renderer, message, cancellation);
    }

    private static async ValueTask<string> ReceiveCoreAsync(Window owner, RendererSession renderer, string message, CancellationToken cancellation)
    {
        var native = await owner.Native.Task.WaitAsync(cancellation).ConfigureAwait(false);
        await renderer.ReceiveAsync(message, cancellation,
            () => native.IsDocumentCurrent(renderer.Epoch) && !renderer.DocumentLifetime.IsCancellationRequested).ConfigureAwait(false);
        return "";
    }

    internal async IAsyncEnumerable<string> Messages(string _, EndpointContext context,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        context.DocumentLifetime.ThrowIfCancellationRequested();
        RendererSession renderer;
        Window window;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (context.WebViewId != DesktopWindow.GetPrimaryWebViewId(context.WindowId) || !windows.TryGetValue(context.WindowId, out window!)
                || !BlazorRenderer.SameOrigin(window.Origin, context.Origin))
                throw new InvalidOperationException("This window is not a local Blazor host.");
            if (window.Native.Task.IsCompletedSuccessfully && !window.Native.Task.Result.IsDocumentCurrent(context.DocumentEpoch))
                throw new OperationCanceledException("The Blazor document disconnected.");
            if (window.Renderer is { } previous)
            {
                if (previous.Active && previous.Epoch == context.DocumentEpoch && !previous.DocumentLifetime.IsCancellationRequested)
                    throw new InvalidOperationException("This window already has a Blazor stream.");
                Retire(window);
            }
            renderer = new RendererSession(services, window.Origin, window.Options, context.DocumentEpoch,
                async uri =>
                {
                    var native = await window.Native.Task.ConfigureAwait(false);
                    if (native.IsDocumentCurrent(context.DocumentEpoch) && !context.DocumentLifetime.IsCancellationRequested)
                        await native.NavigateAsync(uri).ConfigureAwait(false);
                }, ReportFailure,
                context.DocumentLifetime, () => window.Native.Task.IsCompletedSuccessfully
                    && window.Native.Task.Result.IsDocumentCurrent(context.DocumentEpoch));
            window.Renderer = renderer;
        }
        using var retirement = cancellation.Register(renderer.Retire);
        try
        {
            await renderer.InitializeAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            yield return "netwiv:blazor-ready";
            await foreach (var message in renderer.Messages.ReadAllAsync(cancellation).ConfigureAwait(false)) yield return message;
        }
        finally
        {
            Task retiring;
            lock (gate)
            {
                if (ReferenceEquals(window.Renderer, renderer)) window.Renderer = null;
                retiring = RetireAsync(renderer);
                cleanup.RemoveAll(task => task.IsCompleted);
                cleanup.Add(retiring);
            }
            await retiring.ConfigureAwait(false);
        }
    }

    internal void ReportFailure(Exception error) => failure.TrySetResult(error);

    private void RemoveWindow(string id, Window entry)
    {
        lock (gate)
        {
            if (windows.TryGetValue(id, out var current) && ReferenceEquals(current, entry)) windows.Remove(id);
            entry.Lifetime.Unregister();
            Retire(entry);
        }
    }

    private void Retire(Window entry)
    {
        lock (gate)
        {
            if (entry.Renderer is not { } renderer) return;
            entry.Renderer = null;
            cleanup.RemoveAll(task => task.IsCompleted);
            cleanup.Add(RetireAsync(renderer));
        }
    }

    private async Task RetireAsync(RendererSession renderer)
    {
        renderer.Retire();
        try { await renderer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (Exception error) { ReportFailure(error); throw; }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            disposed = true;
            return new ValueTask(disposal ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        Task[] pending;
        lock (gate)
        {
            foreach (var window in windows.Values) Retire(window);
            foreach (var window in windows.Values) window.Lifetime.Unregister();
            windows.Clear();
            pending = cleanup.ToArray();
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
        if (failure.Task.IsCompletedSuccessfully) throw new InvalidOperationException("The Blazor host failed.", failure.Task.Result);
    }

    private static AssetBundle CreateFrameworkAssets()
    {
        var official = new ManifestEmbeddedFileProvider(typeof(Microsoft.AspNetCore.Components.WebView.WebViewManager).Assembly);
        byte[] Embedded(string name)
        {
            using var stream = typeof(BlazorDesktopHost).Assembly.GetManifestResourceStream(name)!;
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }
        var files = new List<AssetFile> {
            new("_netwiv/blazor.js", Embedded("NetWiv.Desktop.Blazor.bridge.js")),
            new("_netwiv/desktop.js", Embedded("NetWiv.Desktop.Blazor.client.js")) };
        foreach (string path in new[] { "_framework/blazor.webview.js", "_framework/blazor.modules.json" })
        {
            using var source = official.GetFileInfo(path).CreateReadStream();
            using var buffer = new MemoryStream();
            source.CopyTo(buffer);
            files.Add(new(path, buffer.ToArray()));
        }
        const string prefix = "NetWiv.Desktop.Blazor.frontend.";
        foreach (string name in typeof(BlazorDesktopHost).Assembly.GetManifestResourceNames())
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".js", StringComparison.Ordinal))
                files.Add(new("_netwiv/netwiv-desktop/" + name[prefix.Length..], Embedded(name)));
        return AssetBundle.FromFiles(files);
    }

    private sealed class Window(Uri origin, BlazorWindowOptions options)
    {
        internal Uri Origin { get; } = origin;
        internal BlazorWindowOptions Options { get; } = options;
        internal TaskCompletionSource<DesktopWindow> Native { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal RendererSession? Renderer { get; set; }
        internal CancellationTokenRegistration Lifetime { get; set; }
    }
}

public static class BlazorServiceCollectionExtensions
{
    public static IServiceCollection AddNetWivDesktopBlazor(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddLogging();
        return services.AddBlazorWebView();
    }
}
