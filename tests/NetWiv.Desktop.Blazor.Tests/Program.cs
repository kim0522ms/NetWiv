using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.Blazor;

internal static class Program
{
    private static async Task<int> Main()
    {
        try
        {
            Options();
            await RenderAndDisconnect(new Uri("https://netwiv.localhost/"));
            await RenderAndDisconnect(new Uri("netwiv://app/"));
            await InvalidOrigins();
            await QueuedInputRevoked();
            await TransportSecurityTests.RunAsync();
            await TransportSecurityTests.NavigationFailuresAsync();
            Console.WriteLine("PASS: Blazor configuration, official render batches, JS roundtrip, document disconnection and scope disposal (managed renderer tests)");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FAIL: " + error.GetType().Name + ": " + error.GetBaseException().Message); return 1; }
    }

    private static BlazorWindowOptions NewOptions()
    {
        var options = new BlazorWindowOptions(AssetBundle.FromFiles([new("index.html", "<div id=app></div>"u8.ToArray())]));
        options.AddRoot<ProbeComponent>("#app");
        return options;
    }

    private static void Options()
    {
        var options = NewOptions();
        Throws<ArgumentException>(() => options.AddRoot<ProbeComponent>("#app"));
        foreach (string host in new[] { "../index.html", "/index.html", "a//index.html", "a\\index.html", "a/%2e%2e/index.html", "https://bad.invalid/" })
        {
            var invalid = new BlazorWindowOptions(options.Assets) { HostPage = host };
            invalid.AddRoot<ProbeComponent>("#app");
            Throws<ArgumentException>(() => invalid.Snapshot());
        }
        var parameters = new Dictionary<string, object?> { ["Name"] = "first" };
        options.RootComponents.Clear();
        options.AddRoot<ProbeComponent>("#app", parameters);
        var frozen = options.Snapshot();
        parameters["Name"] = "changed";
        Check((string)frozen.RootComponents[0].Parameters["Name"]! == "first", "Snapshot retained mutable parameters.");
        Throws<InvalidOperationException>(() => new BlazorWindowOptions(options.Assets).Snapshot());
    }

    private static async Task RenderAndDisconnect(Uri origin)
    {
        var probe = new ProbeState();
        await using var services = new ServiceCollection().AddNetWivDesktopBlazor().AddSingleton(probe)
            .AddScoped<ScopedProbe>().BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        Exception? failure = null;
        var session = new RendererSession(services, origin, NewOptions(), "1", _ => Task.CompletedTask, error => failure = error);
        await session.InitializeAsync();
        await session.ReceiveAsync("__bwv:[\"AttachPage\",\"" + origin + "\",\"" + origin + "\"]", CancellationToken.None);
        var root = await probe.Root.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var batch = await Message(session, "RenderBatch");
        await session.ReceiveAsync("__bwv:[\"OnRenderCompleted\"," + batch[1].GetInt64() + ",null]", CancellationToken.None);
        var js = root.JS.InvokeAsync<string>("test.echo", ["hello"]).AsTask();
        var call = await Message(session, "BeginInvokeJS");
        var id = call[1].GetInt64();
        var nested = "[" + id + ",true,\"roundtrip\"]";
        await session.ReceiveAsync("__bwv:[\"EndInvokeJS\"," + id + ",true," + JsonSerializer.Serialize(nested) + "]", CancellationToken.None);
        Check(await js.WaitAsync(TimeSpan.FromSeconds(3)) == "roundtrip", "Microsoft JSRuntime lost its result.");
        var pending = root.JS.InvokeVoidAsync("test.pending").AsTask();
        await Message(session, "BeginInvokeJS");
        session.Retire();
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        await ThrowsAsync<JSException>(() => pending);
        await root.Lifetime.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await ThrowsAsync<JSException>(() => root.JS.InvokeVoidAsync("test.afterRetirement").AsTask());
        Check(failure is null, "Expected retirement was reported as renderer failure.");
        await session.DisposeAsync();
    }

    private static async Task InvalidOrigins()
    {
        await using var services = new ServiceCollection().AddNetWivDesktopBlazor().AddSingleton(new ProbeState())
            .AddScoped<ScopedProbe>().BuildServiceProvider();
        var dispatcher = Dispatcher.CreateDefault();
        await using var renderer = new BlazorRenderer(services, dispatcher, new Uri("https://netwiv.localhost/"),
            "index.html", _ => { }, _ => Task.CompletedTask, _ => { }, () => true);
        foreach (string address in new[] { "https://bad.invalid/", "https://netwiv.localhost:444/", "https://user@netwiv.localhost/", "http://netwiv.localhost/" })
        {
            Throws<ArgumentException>(() => renderer.Receive("__bwv:[\"AttachPage\",\"" + address + "\",\"" + address + "\"]"));
            Throws<InvalidOperationException>(() => renderer.Navigate(address));
        }
        Check(!await renderer.TryDispatchAsync(_ => throw new InvalidOperationException("Foreign attachment created a scope.")), "Foreign page attached.");
    }

    private static async Task QueuedInputRevoked()
    {
        await using var services = new ServiceCollection().AddNetWivDesktopBlazor().AddSingleton(new ProbeState())
            .AddScoped<ScopedProbe>().BuildServiceProvider();
        Exception? failure = null;
        await using var session = new RendererSession(services, new Uri("https://netwiv.localhost/"), NewOptions(),
            "revoked", _ => Task.CompletedTask, error => failure = error);
        await session.InitializeAsync();
        await ThrowsAsync<OperationCanceledException>(() => session.ReceiveAsync(
            "__bwv:[\"AttachPage\",\"https://netwiv.localhost/\",\"https://netwiv.localhost/\"]", CancellationToken.None, () => false));
        Check(!session.Active && failure is null, "Queued input after native invalidation was not retired cleanly.");
    }

    private static async Task<JsonElement> Message(RendererSession session, string type)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            string payload = await session.Messages.ReadAsync(timeout.Token);
            using var message = JsonDocument.Parse(payload.AsMemory(6));
            if (message.RootElement[0].GetString() == type) return message.RootElement.Clone();
        }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action().WaitAsync(TimeSpan.FromSeconds(3)); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}

internal sealed class ProbeState
{
    internal TaskCompletionSource<ProbeComponent> Root { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class ScopedProbe : IAsyncDisposable
{
    internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask DisposeAsync() { Disposed.TrySetResult(); return ValueTask.CompletedTask; }
}

internal sealed class ProbeComponent : ComponentBase
{
    [Inject] public ProbeState State { get; set; } = null!;
    [Inject] public IJSRuntime JS { get; set; } = null!;
    [Inject] public ScopedProbe Lifetime { get; set; } = null!;
    [Parameter] public string? Name { get; set; }
    protected override void OnInitialized() => State.Root.TrySetResult(this);
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenElement(0, "p");
        builder.AddContent(1, "Official managed renderer");
        builder.CloseElement();
    }
}
