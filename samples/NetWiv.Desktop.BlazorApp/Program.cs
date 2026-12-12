using Microsoft.Extensions.DependencyInjection;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.Blazor;
using NetWiv.Desktop.BlazorApp;
using System.Text.Json.Serialization;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try { Run(args.Contains("--smoke", StringComparer.Ordinal)); return 0; }
        catch (Exception error)
        {
            Console.Error.WriteLine("FAIL: Blazor desktop: " + error.GetType().Name + ": " + error.Message);
            for (var inner = error.InnerException; inner is not null; inner = inner.InnerException)
                Console.Error.WriteLine(inner.GetType().Name + ": " + inner.Message);
            return 1;
        }
    }

    private static void Run(bool smoke)
    {
        var state = new DemoState(smoke);
        var registration = new ServiceCollection().AddNetWivDesktopBlazor();
        registration.AddSingleton(state);
        registration.AddScoped<PageLifetime>();
        var services = registration.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
#if NETWIV_WINDOWS
        IDesktopBackend backend = new NetWiv.Desktop.Windows.WindowsDesktopBackend();
#elif NETWIV_LINUX
        IDesktopBackend backend = new NetWiv.Desktop.Linux.LinuxDesktopBackend();
#elif NETWIV_MACOS
        IDesktopBackend backend = new NetWiv.Desktop.MacOS.MacOSDesktopBackend();
#else
        throw new PlatformNotSupportedException();
#endif
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = !smoke;
        builder.Endpoints.Add("sample.failure", SampleJson.Default.String, SampleJson.Default.String, (message, _, _) =>
        { state.Complete(message); return ValueTask.FromResult(""); });
        builder.Permissions.AllowLocal("sample.failure");
        builder.Endpoints.Add("sample.child", SampleJson.Default.String, SampleJson.Default.String, (message, context, _) =>
        {
            if (message != "denied" || context.WebViewId != "blazor-child") throw new InvalidOperationException("Child WebView authority assertion failed.");
            state.ChildDenied.TrySetResult();
            return ValueTask.FromResult("");
        });
        builder.Permissions.AllowLocal("sample.child");
        var host = new BlazorDesktopHost(builder, services);
        using var application = builder.Build();
        try
        {
            application.Run(async session =>
            {
                var assets = AssetBundle.FromDirectory(Path.Combine(AppContext.BaseDirectory, "wwwroot"), new AssetBundleOptions
                { ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'" });
                var options = new BlazorWindowOptions(assets);
                options.AddRoot<Counter>("#app");
                var window = await host.CreateWindowAsync(session, new WindowOptions
                { Title = "NetWiv Blazor", Width = 760, Height = 600 }, options);
                if (!smoke) return;
                try
                {
#if NETWIV_LINUX
                    await session.Dispatcher.InvokeAsync(() => { LinuxBlazorSmoke.VerifyDisplay(); return true; });
#endif
                    await AwaitPhase(state.First.Task, host);
                    var first = state.Pages[0];
                    var child = await window.CreateWebViewAsync("blazor-child", new WebViewOptions
                    { LocalPath = "child.html", ResourceHandler = assets.HandleAsync }, new LogicalRect(0, 0, 120, 80));
                    await AwaitPhase(state.ChildDenied.Task, host);
                    await child.CloseAsync();
                    await VerifyMultipleViewsAsync(host, session, window, state);
                    await window.NavigateAsync(new Uri(session.LocalAssetBase, "second"));
                    await AwaitPhase(state.Second.Task, host);
                    await first.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await first.PendingDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (state.Pages.Count != 2 || state.Pages[1].Disposed.Task.IsCompleted)
                        throw new InvalidOperationException("Document scopes were reused or retired out of order.");
                    await window.CloseAsync();
                    var replacement = await host.CreateWindowAsync(session, new WindowOptions
                    { Title = "NetWiv Blazor recreated window", Width = 760, Height = 600 }, options);
                    await AwaitPhase(state.Recreated.Task, host);
                    if (state.Pages.Count != 3) throw new InvalidOperationException("Recreating a window reused its previous renderer.");
                    await replacement.CloseAsync();
                }
                finally { await session.StopAsync(); }
            });
        }
        finally
        {
            try { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            finally { services.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }
        if (smoke)
        {
            if (!state.Second.Task.IsCompletedSuccessfully || state.Pages.Any(page => !page.Disposed.Task.IsCompletedSuccessfully))
                throw new InvalidOperationException("The final Blazor document was not disposed.");
            Console.WriteLine("PASS: independent Blazor DOM click, input binding, JS interop, local routing, child authority denial, navigation revocation, window ID reuse and scoped cleanup");
        }
    }

    private static async Task VerifyMultipleViewsAsync(BlazorDesktopHost host, DesktopSession session, DesktopWindow main, DemoState state)
    {
        BlazorWindowOptions Options(string name)
        {
            var html = $"<!doctype html><html><head><base href='/'><title>{name}</title><script src='/check.js'></script><script type='module' src='/_netwiv/blazor.js'></script></head><body><div id='app'></div></body></html>";
            var bundle = AssetBundle.FromFiles([
                new("tool.html", System.Text.Encoding.UTF8.GetBytes(html)),
                new("check.js", "globalThis.checkTool = () => document.title + ':' + document.querySelector('#tool').textContent;"u8.ToArray())
            ], new AssetBundleOptions { ContentSecurityPolicy = "default-src 'self'; base-uri 'self'; object-src 'none'" });
            var options = new BlazorWindowOptions(bundle) { HostPage = "tool.html" };
            options.AddRoot<Tool>("#app", new Dictionary<string, object?> { [nameof(Tool.Name)] = name });
            return options;
        }

        async Task<(string Value, PageLifetime Scope)> Read()
        {
            var read = state.Tools.Reader.ReadAsync().AsTask();
            await AwaitPhase(read, host);
            var (value, scope) = await read;
            if (scope.Disposed.Task.IsCompleted || scope == state.Pages[0])
                throw new InvalidOperationException("Invalid Blazor tool scope.");
            return (value, scope);
        }

        async Task<PageLifetime> Ready(string expected)
        {
            var (value, scope) = await Read();
            if (value != expected) throw new InvalidOperationException($"Expected {expected}, got {value}.");
            return scope;
        }

        async Task CheckBoth(string childDom, PageLifetime childScope, string windowDom, PageLifetime windowScope)
        {
            var updates = new[] { await Read(), await Read() };
            if (!updates.Contains((childDom, childScope)) || !updates.Contains((windowDom, windowScope)))
                throw new InvalidOperationException("The shared counter or a view-local event reached the wrong renderer.");
        }

        var tool = await host.CreateWindowAsync(session, new WindowOptions { Id = "tool", Width = 420, Height = 280 }, Options("window"));
        var first = await Ready("window:window 0/0");
        var bounds = new LogicalRect(0, 0, 240, 120);
        var child = await host.CreateWebViewAsync(session, main.Id, "tool", Options("child"), bounds);
        var second = await Ready("child:child 0/0");
        if (ReferenceEquals(first, second)) throw new InvalidOperationException("The tools shared a page scope.");
        const string click = "document.querySelector('#tool').click()";
        await child.EvaluateAsync(click);
        await CheckBoth("child:child 1/1", second, "window:window 0/1", first);
        await child.CloseAsync();
        await AwaitPhase(second.Disposed.Task, host);
        var reopened = await host.CreateWebViewAsync(session, main.Id, "tool", Options("reopened"), bounds);
        var third = await Ready("reopened:reopened 0/1");
        if (third == second || third == first) throw new InvalidOperationException("Reopened child reused a scope.");
        await tool.WebView.EvaluateAsync(click);
        await CheckBoth("reopened:reopened 0/2", third, "window:window 1/2", first);
        await tool.CloseAsync();
        await AwaitPhase(first.Disposed.Task, host);
        await reopened.EvaluateAsync(click);
        if (await Ready("reopened:reopened 1/3") != third) throw new InvalidOperationException("Window close affected its sibling.");
        await reopened.CloseAsync();
        await AwaitPhase(third.Disposed.Task, host);
        if (state.Pages[0].Disposed.Task.IsCompleted) throw new InvalidOperationException("The main renderer was retired.");
        Console.WriteLine("PASS: concurrent Blazor windows and registered child, distinct assets, DOM events, shared singleton and independent scopes");
    }

    private static async Task AwaitPhase(Task phase, BlazorDesktopHost host)
    {
        var completed = await Task.WhenAny(phase, host.Failure).WaitAsync(TimeSpan.FromSeconds(40));
        if (completed == host.Failure) throw new InvalidOperationException("The renderer failed.", await host.Failure);
        await phase;
    }
}

[JsonSerializable(typeof(string))]
internal partial class SampleJson : JsonSerializerContext;
