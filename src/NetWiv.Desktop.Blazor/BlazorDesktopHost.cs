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
    private readonly Dictionary<string, View> views = new(StringComparer.Ordinal);
    private readonly List<Task> cleanup = [];
    private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AssetBundle framework;
    private volatile bool disposed;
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
        var view = await CreateAsync(session, DesktopWindow.GetPrimaryWebViewId(window.Id), blazor,
            async options => (await session.CreateWindowAsync(window, options, beforeAdmission).ConfigureAwait(false)).WebView,
            beforeAdmission).ConfigureAwait(false);
        return view.Parent;
    }

    /// <summary>Creates a child with its own Blazor components, assets and document scope.</summary>
    public ValueTask<DesktopWebView> CreateWebViewAsync(DesktopSession session, string windowId, string id,
        BlazorWindowOptions blazor, LogicalRect bounds, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var parent = session.GetWindow(windowId);
        return CreateAsync(session, id, blazor, options => parent.CreateWebViewAsync(id, options, bounds, beforeAdmission),
            beforeAdmission);
    }

    private async ValueTask<DesktopWebView> CreateAsync(DesktopSession session, string id, BlazorWindowOptions blazor,
        Func<WebViewOptions, ValueTask<DesktopWebView>> create, CancellationToken beforeAdmission)
    {
        ArgumentNullException.ThrowIfNull(blazor);
        var entry = new View(session.LocalAssetBase, blazor.Snapshot());
        var page = new Uri(entry.Origin, entry.Options.HostPage);
        if (IsFrameworkAsset(page))
            throw new ArgumentException("The host page cannot use a reserved Blazor path.", nameof(blazor));
        var response = await entry.Options.Assets.HandleAsync(new ResourceRequest(page, "HEAD", [], default), beforeAdmission).ConfigureAwait(false);
        if (response.Status != 200) throw new FileNotFoundException("The Blazor host page is missing.", entry.Options.HostPage);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (views.TryGetValue(id, out var previous) && previous.Native.Task.IsCompletedSuccessfully
                && previous.Native.Task.Result.IsClosed) RemoveView(id, previous);
            if (!views.TryAdd(id, entry)) throw new ArgumentException("The Blazor WebView ID is already registered.", nameof(id));
        }
        try
        {
            var native = await create(new WebViewOptions
            {
                LocalPath = entry.Options.HostPage,
                DevTools = entry.Options.DevTools,
                DevelopmentAssets = entry.Options.Assets,
                ResourceHandler = (request, cancellation) => HandleResourceAsync(entry, request, cancellation)
            }).ConfigureAwait(false);
            lock (gate)
            {
                if (!disposed && views.TryGetValue(id, out var current) && ReferenceEquals(current, entry))
                {
                    entry.Native.SetResult(native);
                    entry.Lifetime = native.Lifetime.Register(() => RemoveView(id, entry));
                    return native;
                }
            }
            if (native.IsPrimary) await native.Parent.CloseAsync().ConfigureAwait(false);
            else await native.CloseAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(BlazorDesktopHost));
        }
        catch
        {
            entry.Native.TrySetCanceled();
            RemoveView(id, entry);
            throw;
        }
    }

    private static bool IsFrameworkAsset(Uri uri) => uri.AbsolutePath.StartsWith("/_framework/", StringComparison.Ordinal)
        || uri.AbsolutePath.StartsWith("/_netwiv/", StringComparison.Ordinal);

    private ValueTask<ResourceResponse> HandleResourceAsync(View view, ResourceRequest request, CancellationToken cancellation)
    {
        if (disposed || view.Native.Task.IsCanceled || (view.Native.Task.IsCompletedSuccessfully && view.Native.Task.Result.IsClosed))
            return ValueTask.FromResult(new ResourceResponse(410, "text/plain", "Gone"u8.ToArray()));
        if (!BlazorRenderer.SameOrigin(view.Origin, request.Uri))
            return ValueTask.FromResult(new ResourceResponse(403, "text/plain", "Forbidden"u8.ToArray()));
        if (IsFrameworkAsset(request.Uri))
            return framework.HandleAsync(request, cancellation);
        return HandleAppResourceAsync(view, request, cancellation);
    }

    private static async ValueTask<ResourceResponse> HandleAppResourceAsync(View view, ResourceRequest request, CancellationToken cancellation)
    {
        var response = await view.Options.Assets.HandleAsync(request, cancellation).ConfigureAwait(false);
        // Only extensionless local client routes fall back to the explicitly chosen host page.
        if (response.Status == 404 && request.Method is "GET" or "HEAD" && !Path.HasExtension(request.Uri.AbsolutePath))
            return await view.Options.Assets.HandleAsync(request with { Uri = new Uri(view.Origin, view.Options.HostPage) }, cancellation).ConfigureAwait(false);
        return response;
    }

    internal ValueTask<string> ReceiveAsync(string message, EndpointContext context, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        RendererSession renderer;
        DesktopWebView native;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!views.TryGetValue(context.WebViewId, out var view) || !view.Native.Task.IsCompletedSuccessfully
                || view.Renderer is not { } current
                || current.DocumentLifetime != context.DocumentLifetime || current.Epoch != context.DocumentEpoch
                || !current.Active || !BlazorRenderer.SameOrigin(view.Origin, context.Origin)
                || !IsCurrent(view.Native.Task.Result, context))
                throw new InvalidOperationException("Connect this document's Blazor message stream first.");
            renderer = current;
            native = view.Native.Task.Result;
        }
        return ReceiveCoreAsync(native, renderer, context, message, cancellation);
    }

    private static bool IsCurrent(DesktopWebView native, EndpointContext context) =>
        native.Parent.Id == context.WindowId && native.Id == context.WebViewId
        && native.DocumentLifetime == context.DocumentLifetime && !context.DocumentLifetime.IsCancellationRequested
        && native.IsDocumentCurrent(context.DocumentEpoch);

    private static async ValueTask<string> ReceiveCoreAsync(DesktopWebView native, RendererSession renderer,
        EndpointContext context, string message, CancellationToken cancellation)
    {
        await renderer.ReceiveAsync(message, cancellation, () => IsCurrent(native, context)).ConfigureAwait(false);
        return "";
    }

    internal async IAsyncEnumerable<string> Messages(string _, EndpointContext context,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        context.DocumentLifetime.ThrowIfCancellationRequested();
        RendererSession renderer;
        View view;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!views.TryGetValue(context.WebViewId, out view!) || !BlazorRenderer.SameOrigin(view.Origin, context.Origin))
                throw new InvalidOperationException("This WebView is not a local Blazor host.");
        }
        // A document may connect before native creation returns. Bind to that exact view before admitting it.
        var native = await view.Native.Task.WaitAsync(cancellation).ConfigureAwait(false);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!IsCurrent(native, context))
                throw new InvalidOperationException("The Blazor document disconnected.");
            if (view.Renderer is { } previous)
            {
                if (previous.Active && previous.Epoch == context.DocumentEpoch && !previous.DocumentLifetime.IsCancellationRequested)
                    throw new InvalidOperationException("This view already has a Blazor stream.");
                Retire(view);
            }
            renderer = new RendererSession(services, view.Origin, view.Options, context.DocumentEpoch,
                async uri =>
                {
                    using var lease = UiExecutionContext.Constrain(() => IsCurrent(native, context), context.DocumentLifetime);
                    await native.NavigateAsync(uri).ConfigureAwait(false);
                }, ReportFailure, context.DocumentLifetime, () => IsCurrent(native, context));
            view.Renderer = renderer;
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
                if (ReferenceEquals(view.Renderer, renderer)) view.Renderer = null;
                retiring = RetireAsync(renderer);
                cleanup.RemoveAll(task => task.IsCompleted);
                cleanup.Add(retiring);
            }
            await retiring.ConfigureAwait(false);
        }
    }

    internal void ReportFailure(Exception error) => failure.TrySetResult(error);

    private void RemoveView(string id, View entry)
    {
        lock (gate)
        {
            if (views.TryGetValue(id, out var current) && ReferenceEquals(current, entry)) views.Remove(id);
            entry.Lifetime.Unregister();
            Retire(entry);
        }
    }

    private void Retire(View entry)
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
            foreach (var view in views.Values) Retire(view);
            foreach (var view in views.Values) view.Lifetime.Unregister();
            views.Clear();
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

    private sealed class View(Uri origin, BlazorWindowOptions options)
    {
        internal Uri Origin { get; } = origin;
        internal BlazorWindowOptions Options { get; } = options;
        internal TaskCompletionSource<DesktopWebView> Native { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
