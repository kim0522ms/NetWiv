using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using NetWiv.BlazorHybrid;
using NetWiv.Runtime;

internal static class MultiWebviewTests
{
    internal static async Task RoutingAndRetirement()
    {
        await using var f = new MultiWebviewFixture();
        var context = await f.Native.Ready.Task;
        Check.Equal(f.Main.AppBaseUri.AbsoluteUri, context.Windows[0].Url);
        Check.Equal("ordinary.html", context.Windows[1].Url);
        Check.Equal(200, (await f.Asset("tool", 0))!.StatusCode);
        f.Change("main", 1);
        var main = await f.Attach("main", 1);
        f.Change("tool", 2);
        var tool = await f.Attach("tool", 2);
        Check.Equal("main-root", main.Name);
        Check.Equal("tool-root", tool.Name);
        Check.True(ReferenceEquals(main.Shared, tool.Shared), "Windows did not share root services.");
        Check.True(!ReferenceEquals(main.Scope, tool.Scope), "Windows reused a page scope.");
        Check.Contains("hybrid-test-root", Encoding.UTF8.GetString((await f.Asset("main", 1))!.Body.Span));
        Check.Contains("tool-host", Encoding.UTF8.GetString((await f.Asset("tool", 2))!.Body.Span));
        Check.Equal(404, (await f.Asset("tool", 2, "app.css"))!.StatusCode);
        Check.Equal(403, (await f.Asset("unregistered", 2))!.StatusCode);
        Check.Equal(410, (await f.Asset("main", 2))!.StatusCode);
        Check.Equal(410, (await f.Asset("tool", 1))!.StatusCode);
        f.Receive("main", 2);
        f.Receive("tool", 1);
        f.Receive("unregistered", 2);
        f.Receive("tool", 2, new Uri("https://foreign.invalid/"));
        await f.Asset("main", 1);
        await f.Asset("tool", 2);
        Check.Equal(2, f.Shared.Pages.Count);
        Check.True(f.Native.Scripts.Any(script => script.Label == "main" && script.Document == 1), "Main renderer was not routed to main.");
        Check.True(f.Native.Scripts.Any(script => script.Label == "tool" && script.Document == 2), "Tool renderer was not routed to tool.");
        Check.True(f.Native.Scripts.All(script => script.Label == "main" ? script.Document == 1 : script.Label == "tool" && script.Document == 2),
            "Renderer output crossed a webview boundary.");
        var mainSends = f.Native.Scripts.Count(script => script.Label == "main");
        await tool.Navigate("tool-route");
        var navigation = f.Native.Scripts.Last();
        Check.Equal("tool", navigation.Label);
        Check.Equal(2UL, navigation.Document);
        Check.Contains("Navigate", navigation.Script);
        Check.Contains("tool-route", navigation.Script);
        Check.Equal(mainSends, f.Native.Scripts.Count(script => script.Label == "main"));

        f.Change("tool", 2, closed: true);
        await tool.Scope.DisposalStarted.Task;
        Check.True(!tool.Scope.Disposed && !main.Scope.DisposalStarted.Task.IsCompleted, "Closing tool affected main or skipped asynchronous cleanup.");
        Check.Equal(410, (await f.Asset("tool", 0))!.StatusCode);
        Check.Equal(200, (await f.Asset("main", 1))!.StatusCode);
        f.Change("tool", 3);
        var replacement = await f.Attach("tool", 3);
        f.Change("tool", 2, closed: true);
        f.Receive("tool", 2);
        f.Change("tool", 2);
        tool.Scope.AllowDisposal.TrySetResult();
        await tool.Scope.DisposedSignal.Task;
        Check.True(!ReferenceEquals(tool.Scope, replacement.Scope) && ReferenceEquals(main.Shared, replacement.Shared),
            "Reopening did not replace only the page scope.");
        Check.Equal(200, (await f.Asset("tool", 3))!.StatusCode);
        Check.Equal(3, f.Shared.Pages.Count);
        Check.True(!replacement.Scope.DisposalStarted.Task.IsCompleted, "A late close retired the replacement.");

        f.Runtime.Exit();
        f.Native.Return.Set();
        await Task.WhenAll(main.Scope.DisposalStarted.Task, replacement.Scope.DisposalStarted.Task);
        main.Scope.AllowDisposal.TrySetResult();
        await main.Scope.DisposedSignal.Task;
        Check.True(!f.Run.IsCompleted, "Shutdown failed to await every page scope.");
        replacement.Scope.AllowDisposal.TrySetResult();
        await f.Run;
        Check.True(replacement.Scope.Disposed, "Shutdown abandoned the replacement scope.");
        Check.Equal(410, (await f.Asset("main", 1))!.StatusCode);
    }

    internal static Task Registration()
    {
        using var services = new ServiceCollection().AddLogging().AddNetWivBlazorHybrid().BuildServiceProvider();
        var native = new FakeRuntime();
        using var files = new PhysicalFileProvider(Path.Combine(AppContext.BaseDirectory, "fixtures"));
        BlazorWebViewOptions Options(string label)
        {
            var options = new BlazorWebViewOptions { WebviewLabel = label, FileProvider = files, HostPage = "index.html" };
            options.RootComponents.Add<EmptyRoot>("#app");
            return options;
        }
        Check.Throws<ArgumentException>(() => new BlazorDesktopRuntime(native, services, Array.Empty<BlazorWebViewOptions>()));
        Check.Throws<ArgumentNullException>(() => new BlazorDesktopRuntime(native, services, (BlazorWebViewOptions[])null!));
        Check.Throws<ArgumentNullException>(() => new BlazorDesktopRuntime(native, services, Options("main"), null!));
        Check.Throws<ArgumentException>(() => new BlazorDesktopRuntime(native, services, Options("main"), Options("main")));
        Check.Throws<ArgumentException>(() => new NetWiv.Builder().UseBlazor(native, Options("main"), Options("main")));
        var foreign = new BlazorWebViewOptions(new Uri("https://foreign.invalid/")) { WebviewLabel = "tool" };
        foreign.RootComponents.Add<EmptyRoot>("#app");
        Check.Throws<ArgumentException>(() => new BlazorDesktopRuntime(native, services, Options("main"), foreign));
        var missing = new BlazorWebViewOptions { WebviewLabel = "tool", HostPage = "fixtures/missing-host-page.html" };
        missing.RootComponents.Add<EmptyRoot>("#app");
        var failing = new BlazorDesktopRuntime(native, services, Options("main"), missing);
        Check.Throws<FileNotFoundException>(() => failing.Run(new RuntimeContext(
            [new("main", "Main", "original.html", 100, 100, default), new("tool", "Tool", "original.html", 100, 100, default)],
            "", _ => { }, _ => { }, _ => null)));
        Check.True(native.Context is null, "Host preparation failure started the native runtime.");
        var duplicate = new BlazorDesktopRuntime(native, services, Options("main"), Options("tool"));
        Check.Throws<InvalidOperationException>(() => duplicate.Run(new RuntimeContext(
            [new("main", "Main", "original.html", 100, 100, default), new("main", "Duplicate", "original.html", 100, 100, default)],
            "", _ => { }, _ => { }, _ => null)));
        Check.True(native.Context is null, "Invalid registration started the native runtime.");
        var main = Options("main");
        var tool = Options("tool");
        native.Return.Set();
        using var app = new NetWiv.Builder().UseServiceProvider(services).UseBlazor(native, main, tool)
            .Window("main", "Main", "original.html", 100, 100)
            .Window("tool", "Tool", "original.html", 100, 100).Build();
        app.Run();
        Check.True(native.Context!.Windows.All(window => window.Url == main.AppBaseUri.AbsoluteUri), "Initial Hybrid windows were not both configured.");

        var childNative = new FakeRuntime();
        childNative.Return.Set();
        new BlazorDesktopRuntime(childNative, services, main, tool).Run(new RuntimeContext(
            [new("container", "Container", "unused.html", 100, 100, default,
                [new("main", "first.html", 0, 0, 50, 100, default), new("tool", "second.html", 50, 0, 50, 100, default),
                 new("ordinary", "ordinary.html", 0, 0, 50, 100, default)])], "", _ => { }, _ => { }, _ => null));
        var children = childNative.Context!.Windows.Single().Webviews!;
        Check.Equal(main.AppBaseUri.AbsoluteUri, children[0].Url);
        Check.Equal(tool.AppBaseUri.AbsoluteUri, children[1].Url);
        Check.Equal("ordinary.html", children[2].Url);
        childNative.Return.Dispose();
        native.Return.Dispose();
        return Task.CompletedTask;
    }
}

internal sealed class MultiWebviewFixture : IAsyncDisposable
{
    private readonly ServiceProvider _services;
    private readonly PhysicalFileProvider _mainFiles = new(Path.Combine(AppContext.BaseDirectory, "fixtures"));
    private readonly PhysicalFileProvider _toolFiles = new(Path.Combine(AppContext.BaseDirectory, "fixtures/tool"));
    internal FakeRuntime Native { get; } = new();
    internal MultiShared Shared { get; } = new();
    internal BlazorWebViewOptions Main { get; }
    internal BlazorDesktopRuntime Runtime { get; }
    internal Task Run { get; }

    internal MultiWebviewFixture()
    {
        _services = new ServiceCollection().AddLogging().AddNetWivBlazorHybrid()
            .AddSingleton(Shared).AddScoped<ScopeProbe>().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Main = Options("main", _mainFiles, "main-root");
        var tool = Options("tool", _toolFiles, "tool-root");
        Runtime = new(Native, _services, Main, tool);
        // Runtime configuration must be a snapshot, including component parameters.
        tool.WebviewLabel = "mutated";
        tool.HostPage = "missing.html";
        Run = Task.Run(() => Runtime.Run(new RuntimeContext(
            [new("main", "Main", "original.html", 100, 100, default), new("ordinary", "Ordinary", "ordinary.html", 100, 100, default)],
            "", _ => { }, _ => { }, _ => null)));
    }

    private static BlazorWebViewOptions Options(string label, IFileProvider files, string root)
    {
        var options = new BlazorWebViewOptions { WebviewLabel = label, FileProvider = files, HostPage = "index.html" };
        options.RootComponents.Add<MultiRoot>("#app", new Dictionary<string, object?> { [nameof(MultiRoot.Name)] = root });
        return options;
    }

    internal void Change(string label, ulong document, bool closed = false) => Native.Context!.OnDocumentChanged!(new(label, document, closed));
    internal void Receive(string label, ulong document, Uri? origin = null) => Native.Context!.OnMessage(new(label, origin ?? Main.AppBaseUri,
        BlazorBridge.Prefix + $"__bwv:[\"AttachPage\",\"{Main.AppBaseUri}\",\"{Main.AppBaseUri}\"]", label, document));
    internal async Task<MultiRoot> Attach(string label, ulong document)
    {
        Receive(label, document);
        return await Shared.Attached.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }
    internal ValueTask<AssetResponse?> Asset(string label, ulong document, string path = "index.html") =>
        Native.Context!.ResolveUriScheme!(new(new Uri(Main.AppBaseUri, path), "GET", new Dictionary<string, string>(), WebviewLabel: label, DocumentId: document));

    public async ValueTask DisposeAsync()
    {
        foreach (var page in Shared.Pages) page.Scope.AllowDisposal.TrySetResult();
        Native.Return.Set();
        try { await Run; }
        finally
        {
            await _services.DisposeAsync();
            _mainFiles.Dispose();
            _toolFiles.Dispose();
            Native.Return.Dispose();
        }
    }
}

internal sealed class MultiShared
{
    internal ConcurrentQueue<MultiRoot> Pages { get; } = new();
    internal Channel<MultiRoot> Attached { get; } = Channel.CreateUnbounded<MultiRoot>();
}

internal sealed class MultiRoot : IComponent
{
    private RenderHandle _handle;
    [Inject] public ScopeProbe Scope { get; set; } = null!;
    [Inject] public MultiShared Shared { get; set; } = null!;
    [Inject] public NavigationManager Navigation { get; set; } = null!;
    [Parameter] public string Name { get; set; } = "";
    public void Attach(RenderHandle renderHandle) => _handle = renderHandle;
    internal Task Navigate(string path) => _handle.Dispatcher.InvokeAsync(() => Navigation.NavigateTo(path, forceLoad: true));
    public Task SetParametersAsync(ParameterView parameters)
    {
        parameters.SetParameterProperties(this);
        Shared.Pages.Enqueue(this);
        Shared.Attached.Writer.TryWrite(this);
        return Task.CompletedTask;
    }
}
