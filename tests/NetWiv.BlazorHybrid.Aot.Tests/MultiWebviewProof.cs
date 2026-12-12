using System.Collections.Concurrent;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NetWiv.Platform.Desktop;

namespace NetWiv.BlazorHybrid.Aot.Tests;

internal static class MultiWebviewProof
{
    internal static int Run(bool managedHost)
    {
        if (managedHost) ProofGate.AssertManagedHost();
        else ProofGate.AssertRuntime(false);
        var state = new MultiWindowState();
        var registrations = new ServiceCollection().AddSingleton(state).AddScoped<MultiWindowScope>();
        if (managedHost) registrations.AddNetWivBlazorHybrid();
        else registrations.AddNetWivBlazorHybridAot(options => options.Components.Register<MultiWindowComponent>());
        var services = registrations.BuildServiceProvider();
        var main = Options("main");
        var tool = Options("tool");
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watchdog = new Timer(_ =>
        {
            Console.Error.WriteLine("FAIL Multi-webview Hybrid proof timed out.");
            Environment.Exit(124);
        }, null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);
        try
        {
            using var app = new Builder().UseServiceProvider(services).UseBlazor(new DesktopRuntime(), main, tool)
                .Window("main", "NetWiv Hybrid main", main.AppBaseUri.AbsoluteUri, 560, 360)
                .Setup(value => _ = VerifyAsync(value)).Build();
            app.Run();
            completed.Task.GetAwaiter().GetResult();
            ProofGate.Check(state.Pages.Count == 3 && state.Pages.All(page => page.Scope.Disposed.Task.IsCompletedSuccessfully),
                "Shutdown did not dispose all three page scopes.");
            Console.WriteLine("PASS two Hybrid windows, runtime creation, separate assets and DOM events, shared singleton, close/recreate and async scope cleanup");
            return 0;
        }
        finally { services.DisposeAsync().AsTask().GetAwaiter().GetResult(); }

        async Task VerifyAsync(App app)
        {
            try
            {
                var first = await state.Attached.Reader.ReadAsync();
                Console.WriteLine("PASS initial Hybrid component rendered");
                ProofGate.Check(first.Label == "main", "The deferred tool attached before creation.");
                await CheckPage(app.Handle, "main", first.Scope.Id, 0);
                Console.WriteLine("PASS main DOM and assets");
                var window = await new WebviewWindowBuilder(app.Handle, "tool")
                    .Title("NetWiv Hybrid tool").Url(tool.AppBaseUri.AbsoluteUri).InnerSize(420, 280).BuildAsync();
                var second = await state.Attached.Reader.ReadAsync();
                Console.WriteLine("PASS runtime-created Hybrid component rendered");
                ProofGate.Check(second.Label == "tool" && !ReferenceEquals(first.Scope, second.Scope) && ReferenceEquals(first.Shared, second.Shared),
                    "The dynamic window did not receive its own scope and shared singleton.");
                await CheckPage(app.Handle, "tool", second.Scope.Id, 0);
                Console.WriteLine("PASS tool DOM and assets");
                await app.Handle.EvaluateScriptAsync("tool", "document.querySelector('#increment').click()");
                await CheckPage(app.Handle, "main", first.Scope.Id, 1);
                await CheckPage(app.Handle, "tool", second.Scope.Id, 1);
                await window.CloseAsync();
                await second.Scope.Disposed.Task;
                Console.WriteLine("PASS tool scope disposed on native close");
                ProofGate.Check(!first.Scope.Disposed.Task.IsCompleted, "Closing tool disposed main.");
                await new WebviewWindowBuilder(app.Handle, "tool")
                    .Title("NetWiv Hybrid reopened tool").Url(tool.AppBaseUri.AbsoluteUri).InnerSize(420, 280).BuildAsync();
                var third = await state.Attached.Reader.ReadAsync();
                Console.WriteLine("PASS recreated Hybrid component rendered");
                ProofGate.Check(third.Label == "tool" && !ReferenceEquals(second.Scope, third.Scope) && ReferenceEquals(first.Shared, third.Shared),
                    "Recreating the label reused a scope or replaced the singleton.");
                await CheckPage(app.Handle, "tool", third.Scope.Id, 1);
                await app.Handle.EvaluateScriptAsync("main", "document.querySelector('#increment').click()");
                await CheckPage(app.Handle, "main", first.Scope.Id, 2);
                await CheckPage(app.Handle, "tool", third.Scope.Id, 2);
                app.Handle.Exit();
                completed.TrySetResult();
            }
            catch (Exception error)
            {
                completed.TrySetException(error);
                app.Handle.Exit(1);
            }
        }
    }

    private static BlazorWebViewOptions Options(string label)
    {
        var options = new BlazorWebViewOptions { WebviewLabel = label, HostPage = $"wwwroot/multi-{label}/index.html" };
        options.RootComponents.Add<MultiWindowComponent>("#app", new Dictionary<string, object?> { [nameof(MultiWindowComponent.Label)] = label });
        return options;
    }

    private static async Task CheckPage(AppHandle app, string label, int scope, int value)
    {
        // Observe actual DOM updates, including cross-window singleton notifications.
        var result = await app.EvaluateScriptAsync(label, $$"""
            new Promise(resolve => {
              const check = () => {
                if (document.querySelector('#value')?.textContent !== '{{value}}') return;
                observer.disconnect();
                resolve([document.body.dataset.host, document.querySelector('#identity').textContent,
                  document.querySelector('#scope').textContent]);
              };
              const observer = new MutationObserver(check);
              observer.observe(document.body, { subtree: true, childList: true, characterData: true });
              check();
            })
            """);
        ProofGate.Check(result[0].GetString() == label && result[1].GetString() == label && result[2].GetString() == scope.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "The wrong host, component or page scope reached the DOM.");
        var asset = await app.EvaluateScriptAsync(label, "fetch('marker.txt').then(response => response.text())");
        ProofGate.Check(asset.GetString()?.Trim() == label, "A same-URL asset was served from another webview's provider or cache.");
    }
}

public sealed class MultiWindowState
{
    private int _value;
    public int Value => Volatile.Read(ref _value);
    public event Action? Changed;
    internal ConcurrentQueue<MultiWindowComponent> Pages { get; } = new();
    internal System.Threading.Channels.Channel<MultiWindowComponent> Attached { get; } = System.Threading.Channels.Channel.CreateUnbounded<MultiWindowComponent>();
    public void Increment()
    {
        Interlocked.Increment(ref _value);
        Changed?.Invoke();
    }
}

public sealed class MultiWindowScope : IAsyncDisposable
{
    private static int _next;
    public int Id { get; } = Interlocked.Increment(ref _next);
    internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async ValueTask DisposeAsync()
    {
        await Task.Yield();
        Disposed.TrySetResult();
    }
}

public partial class MultiWindowComponent : ComponentBase, IDisposable
{
    [Inject] public MultiWindowState Shared { get; set; } = null!;
    [Inject] public MultiWindowScope Scope { get; set; } = null!;
    [Parameter] public string Label { get; set; } = "";
    protected override void OnInitialized()
    {
        Shared.Pages.Enqueue(this);
        Shared.Changed += Refresh;
    }
    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender) Shared.Attached.Writer.TryWrite(this);
    }
    private void Refresh() => _ = InvokeAsync(StateHasChanged);
    public void Dispose() => Shared.Changed -= Refresh;
}
