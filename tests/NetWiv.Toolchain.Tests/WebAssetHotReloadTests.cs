using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Text.Json;
using NetWiv.Toolchain;

/// <summary>An app serving its own Razor UI over loopback, without NetWiv.Desktop.Blazor.</summary>
internal static class WebAssetHotReloadTests
{
    public static async Task RunAsync(string temporary, string repository)
    {
        var app = Path.Combine(temporary, "loopback Razor");
        Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
        var reserved = new TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        var url = "http://127.0.0.1:" + ((IPEndPoint)reserved.LocalEndpoint).Port + "/";
        reserved.Stop();

        string Source(string path) => SecurityElement.Escape(Path.Combine(repository, "src", path))!;
        File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), """{ "schemaVersion": 1 }""");
        File.WriteAllText(Path.Combine(app, "App.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <Import Project="{Source("NetWiv.Desktop.Sdk/buildTransitive/NetWiv.Desktop.Sdk.props")}" />
              <PropertyGroup><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{Source("NetWiv.Desktop/NetWiv.Desktop.csproj")}" />
                <ProjectReference Include="{Source("NetWiv.Desktop.Sdk/NetWiv.Desktop.Sdk.csproj")}" ReferenceOutputAssembly="false" GlobalPropertiesToRemove="RuntimeIdentifier;SelfContained;PublishAot" />
              </ItemGroup>
              <Import Project="{Source("NetWiv.Desktop.Sdk/buildTransitive/NetWiv.Desktop.Sdk.targets")}" />
            </Project>
            """);
        File.WriteAllText(Path.Combine(app, "Program.cs"), $$"""
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
            builder.Logging.ClearProviders();
            builder.Services.AddRazorComponents();
            var web = builder.Build();
            web.UseStaticFiles();
            web.UseAntiforgery();
            var identity = Guid.NewGuid().ToString("N");
            web.MapGet("/identity", () => identity);
            web.MapRazorComponents<Loopback.Page>();
            web.Run({{JsonSerializer.Serialize(url.TrimEnd('/'))}});
            """);
        File.WriteAllText(Path.Combine(app, "Page.razor"), """
            @namespace Loopback
            @page "/"
            <p>Loopback</p>
            """);
        var scoped = Path.Combine(app, "Page.razor.css");
        var site = Path.Combine(app, "wwwroot", "site.css");
        File.WriteAllText(scoped, "p { width: 1px; }");
        File.WriteAllText(site, "body { margin: 1px; }");

        using var http = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(5) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var originalError = Console.Error;
        using var errors = new RecordingWriter(originalError);
        Console.SetError(errors);
        var running = ToolchainCli.RunAsync(["dev", "--directory", app], timeout.Token);
        try
        {
            var identity = await WaitAsync("identity", text => text.Length == 32);
            await WaitAsync("App.styles.css", text => text.Contains("width: 1px"));
            var width = 1;
            await EditScopedAsync();
            File.WriteAllText(site, "body { margin: 2px; }");
            await WaitAsync("site.css", text => text.Contains("margin: 2px"));
            File.WriteAllText(Path.Combine(app, "wwwroot", "new.css"), "body { padding: 1px; }");
            // The file server alone satisfies the check above. A later isolated bundle proves
            // that dotnet watch survived both static asset changes.
            await EditScopedAsync();
            if (await WaitAsync("identity", _ => true) != identity)
                throw new InvalidOperationException("A stylesheet edit restarted the application.");

            async Task EditScopedAsync()
            {
                // The app can start before dotnet watch has loaded its workspace. Reissue distinct content.
                while (true)
                {
                    var expected = $"width: {++width}px";
                    File.WriteAllText(scoped, "p { " + expected + "; }");
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(10));
                    try { await WaitAsync("App.styles.css", text => text.Contains(expected), attempt.Token); return; }
                    catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
                }
            }
        }
        finally
        {
            timeout.Cancel();
            try { await running; }
            finally { Console.SetError(originalError); }
        }
        if (await running != 130) throw new InvalidOperationException("The loopback development session did not stop cleanly.");
        if (errors.Text.Contains("Scoped CSS compilation failed", StringComparison.Ordinal))
            throw new InvalidOperationException("The CLI requested an isolated CSS refresh the project does not provide.");

        async Task<string> WaitAsync(string path, Func<string, bool> ready, CancellationToken? cancellation = null)
        {
            var token = cancellation ?? timeout.Token;
            while (!running.IsCompleted)
            {
                try { if (await http.GetStringAsync(path, token) is var text && ready(text)) return text; }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!token.IsCancellationRequested) { }
                await Task.Delay(100, token);
            }
            throw new InvalidOperationException($"The loopback development session exited before serving the expected {path}.");
        }
    }

    private sealed class RecordingWriter(TextWriter inner) : TextWriter
    {
        private readonly StringBuilder text = new();
        public override Encoding Encoding => inner.Encoding;
        public string Text { get { lock (text) return text.ToString(); } }
        public override void Write(char value) { inner.Write(value); lock (text) text.Append(value); }
        public override void WriteLine(string? value) { inner.WriteLine(value); lock (text) text.AppendLine(value); }
    }
}
