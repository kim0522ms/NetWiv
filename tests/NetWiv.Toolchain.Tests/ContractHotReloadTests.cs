using System.Text.Json;
using NetWiv.Toolchain;

internal static class ContractHotReloadTests
{
    public static async Task RunAsync(string temporary, string repository)
    {
        var app = Path.Combine(temporary, "IPC contract");
        Starter.Create(app, ToolchainCli.CurrentPackageVersion, repository, framework: "net8.0");
        var state = Directory.CreateDirectory(Path.Combine(app, ".netwiv")).FullName;
        File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            frontendContractDirectory = "generated",
            beforeBuild = new { fileName = "dotnet", arguments = new[] { typeof(Program).Assembly.Location, "--child", "hot-frontend" } }
        }));
        File.WriteAllText(Path.Combine(app, "Program.cs"), """
            using System.Text.Json;
            using NetWiv.Desktop;
            using NetWiv.Desktop.Generated;

            var endpoint = Commands.Id();
            var registry = new EndpointRegistry();
            DesktopEndpoints.Register(registry);
            var permissions = new EndpointPermissions();
            permissions.AllowBackend("test", endpoint);
            using var dispatcher = new EndpointDispatcher(registry, permissions);
            var grant = dispatcher.CreateInvokeAuthorization("test");
            var id = Guid.NewGuid().ToString("N");
            var signal = Environment.GetEnvironmentVariable("NETWIV_DEV_ASSET_SIGNAL")!;
            string last = "";
            using var input = JsonDocument.Parse("24");
            while (true)
            {
                using (var stream = new FileStream(signal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    var current = reader.ReadToEnd();
                    if (current.Length != 0 && current != last)
                    {
                        last = current;
                        var asset = File.ReadAllText(Path.Combine("wwwroot", "test.txt"));
                        File.WriteAllText(Path.Combine(".netwiv", "received-" + asset), id);
                    }
                }
                var output = await dispatcher.InvokeAsync(grant, endpoint, input.RootElement);
                var file = Path.Combine(".netwiv", endpoint + "-" + output.GetString());
                if (!File.Exists(file)) File.WriteAllText(file, id);
                await Task.Delay(100);
            }
            """);
        var source = Path.Combine(app, "Commands.cs");
        const string first = """
            using NetWiv.Desktop;

            public static class Commands
            {
                public static string Id() => "alpha";
                [DesktopEndpoint("alpha")]
                public static string Invoke(int input) => "first" + input;
            }
            """;
        var second = first.Replace("first", "second");
        File.WriteAllText(source, first);
        var types = Path.Combine(app, "generated", "endpoints.ts");
        var schema = Path.Combine(app, "generated", "endpoints.schema.json");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var running = ToolchainCli.RunAsync(["dev", "--directory", app], timeout.Token);
        try
        {
            var original = await WaitAsync("alpha-first24");
            CheckExport("alpha");
            var frontend = Path.Combine(app, "theme.txt");
            File.WriteAllText(frontend, "incomplete");
            await WaitAsync("build-failed");
            File.WriteAllText(frontend, "fixed");
            if (await WaitAsync("received-fixed") != original)
                throw new InvalidOperationException("A frontend build restarted the application.");
            if (File.Exists(Path.Combine(state, "received-incomplete")))
                throw new InvalidOperationException("A failed frontend build published its partial output.");
            // Even a rewrite within the same filesystem timestamp tick must be observable.
            var sentinel = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(types, sentinel);
            File.SetLastWriteTimeUtc(schema, sentinel);
            var timestamps = (File.GetLastWriteTimeUtc(types), File.GetLastWriteTimeUtc(schema));
            // The app can start before dotnet watch has loaded the initial workspace.
            var edited = await WaitAsync("alpha-second24", second);
            if (original != edited || timestamps != (File.GetLastWriteTimeUtc(types), File.GetLastWriteTimeUtc(schema)))
                throw new InvalidOperationException("A method-only update restarted the app or rewrote the frontend contract.");

            File.WriteAllText(source, second.Replace("alpha", "beta"));
            if (await WaitAsync("beta-second24") == original)
                throw new InvalidOperationException("The edited endpoint was not re-registered on application startup.");
            CheckExport("beta");
        }
        finally
        {
            timeout.Cancel();
            if (await running != 130) throw new InvalidOperationException("The IPC development session did not stop cleanly.");
        }

        void CheckExport(string endpoint)
        {
            if (File.ReadAllText(Path.Combine(state, "frontend-id")) != endpoint)
                throw new InvalidOperationException("The frontend did not build against the latest schema.");
            using var exported = JsonDocument.Parse(File.ReadAllText(schema));
            if (exported.RootElement.GetProperty("endpoints").EnumerateArray().Single().GetProperty("id").GetString() != endpoint ||
                !File.ReadAllText(types).Contains($"[\"{endpoint}\"]", StringComparison.Ordinal))
                throw new InvalidOperationException("The generated contract does not match the running endpoint.");
        }

        async Task<string> WaitAsync(string name, string? edit = null)
        {
            var file = Path.Combine(state, name);
            for (var attempt = 0; !running.IsCompleted; attempt++)
            {
                if (edit is not null && attempt % 25 == 0)
                    File.WriteAllText(source, edit + $" // {attempt}");
                await Task.Delay(100, timeout.Token);
                try { if (File.Exists(file) && File.ReadAllText(file) is { Length: 32 } id) return id; }
                catch (IOException) { }
            }
            throw new InvalidOperationException($"IPC development session exited before producing {name}.");
        }
    }
}
