using System.Diagnostics;
using System.Text.Json;
using NetWiv.Toolchain;

internal static class CliWorkflowTests
{
    internal static System.IO.Pipes.NamedPipeServerStream CreateReadyPipe(string name) =>
        new(name, System.IO.Pipes.PipeDirection.In, 1, System.IO.Pipes.PipeTransmissionMode.Byte,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);

    internal static async Task<(int Parent, int Child)> ReadReadyAsync(System.IO.Pipes.NamedPipeServerStream ready)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ready.WaitForConnectionAsync(guard.Token);
        var payload = new byte[sizeof(int) * 2];
        await ready.ReadExactlyAsync(payload, guard.Token);
        return (System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload),
            System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(sizeof(int))));
    }

    public static async Task<int> RunServerAsync(string url, string processFile, string childFile)
    {
        var pipe = "server-" + Guid.NewGuid().ToString("N");
        using var ready = CreateReadyPipe(pipe);
        using var child = ProcessRunner.Start(new() { FileName = "dotnet", Arguments = [typeof(Program).Assembly.Location, "--child", "wait", pipe, Environment.ProcessId.ToString()] }, Environment.CurrentDirectory);
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, new Uri(url).Port);
        try
        {
            var pids = await ReadReadyAsync(ready);
            if (pids != (Environment.ProcessId, child.Id)) throw new InvalidOperationException("Unexpected server child.");
            File.WriteAllText(processFile, pids.Parent.ToString());
            File.WriteAllText(childFile, pids.Child.ToString());
            listener.Start();
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, leaveOpen: true);
                while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray());
            }
        }
        finally
        {
            listener.Stop();
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
    }

    public static async Task<int> RunAsync(string[] args, Action<string, string, string> prepareDesktopFixture)
    {
        var temporary = Path.Combine(FixturePaths.TemporaryBase, "netwiv-workflows-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        var sdkPin = Path.Combine(RepositoryRoot(), "global.json");
        if (File.Exists(sdkPin)) File.Copy(sdkPin, Path.Combine(temporary, "global.json"));
        var count = 0;
        try
        {
            if (!args.Contains("--selected-consumers") && !args.Contains("--isolated-watcher"))
            {
                var root = Path.Combine(temporary, "existing frontend");
                var blazor = Path.Combine(temporary, "razor starter");
                Check(await ToolchainCli.RunAsync(["init", blazor, "--blazor", "--framework", "net10.0", "--framework-source", RepositoryRoot()]) == 0);
                var project = File.ReadAllText(Path.Combine(blazor, "App.csproj"));
                Check(project.Contains("<TargetFramework>net10.0</TargetFramework>") && project.Contains("<OutputType>WinExe</OutputType>")
                    && project.Contains("Microsoft.NET.Sdk.Razor") && File.Exists(Path.Combine(blazor, "Counter.razor")));
                Check(await ToolchainCli.RunAsync(["dev", "--hot-reload", "--no-watch"]) == 1);
                Check(await ToolchainCli.RunAsync(["dev", "--hot-reload", "--aot"]) == 1);
                Check(await ToolchainCli.RunAsync(["dev", "--hot-reload", "--no-hot-reload"]) == 1);
                Passed("managed Blazor starter, target framework, WinExe and conflicting hot reload flags");
                Check(ProjectTools.ReadProject(temporary, "razor starter", "netwiv_project_info").Contains("App.csproj"));
                Throws<InvalidDataException>(() => ProjectTools.ReadProject(blazor, "..", "netwiv_project_info"));
                var contract = Path.Combine(blazor, "obj", "Release", "net10.0", "netwiv-frontend");
                Directory.CreateDirectory(contract);
                var schema = Path.Combine(contract, "endpoints.schema.json");
                File.WriteAllText(schema, "{}");
                Throws<InvalidDataException>(() => ProjectTools.ReadProject(blazor, null, "netwiv_commands"));
                File.WriteAllText(schema, """{"endpoints":[],"events":{"ready":"boolean"}}""");
                Check(ProjectTools.ReadProject(blazor, ".", "netwiv_commands") == File.ReadAllText(schema));
                Passed("read-only MCP project selection, contract validation and root containment");
                var verifier = Path.Combine(AppContext.BaseDirectory, "NetWiv.Toolchain.Tests" + (OperatingSystem.IsWindows() ? ".exe" : ""));
                foreach (var payload in new[] { "busy", "invalid", "busy-invalid" })
                {
                    var imagePath = Path.Combine(temporary, payload + ".dmg");
                    File.WriteAllText(imagePath, payload);
                    if (payload == "busy") await DesktopBundler.VerifyDmgAsync(verifier, imagePath, temporary, default);
                    else await ThrowsAsync<InvalidOperationException>(() => DesktopBundler.VerifyDmgAsync(verifier, imagePath, temporary, default));
                    Check(File.ReadAllText(Path.Combine(temporary, payload + ".attempt")) == (payload == "invalid" ? "I" : "IC"));
                    Check(File.ReadAllText(imagePath) == payload && !Directory.EnumerateFiles(temporary, ".verify-*.dmg").Any());
                }
                Passed("contended disk images require an independently verified copy and checksum failures stop packaging");
                Directory.CreateDirectory(Path.Combine(root, "dist"));
                foreach (var name in new[] { "package.json", "README.md", ".gitignore", "NuGet.Config", "dist/index.html" })
                    File.WriteAllText(Path.Combine(root, name), "preserve " + name);
                var original = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToDictionary(file => file, File.ReadAllBytes);
                Check(await ToolchainCli.RunAsync(["init", root, "--yes", "--integrate", "--assets", "dist", "--version", "0.1.0-dev", "--framework-source", RepositoryRoot()]) == 0);
                foreach (var pair in original) Check(File.ReadAllBytes(pair.Key).SequenceEqual(pair.Value));
                Check(!File.Exists(Path.Combine(root, "dotnet-tools.json")));
                var configuration = DesktopConfiguration.Load(root);
                Check(configuration.Project == "src-netwiv/App.csproj" && configuration.AssetsDirectory == "dist");
                Check(File.Exists(Path.Combine(root, "src-netwiv/frontend/netwiv-desktop/index.js")));
                Passed("existing frontend integration preserves every original file");

                foreach (var conflict in new[] { "src-netwiv", "netwiv.conf.json", "NuGet.Config", "dotnet-tools.json", ".config/dotnet-tools.json" })
                {
                    var target = Path.Combine(temporary, "conflict-" + conflict.Replace('.', '-').Replace('/', '-'));
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(target, conflict))!);
                    File.WriteAllText(Path.Combine(target, conflict), "preserve");
                    Throws<IOException>(() => Starter.Integrate(target, "dist", "0.1.0-dev", source: "https://example.invalid/feed"));
                    Check(File.ReadAllText(Path.Combine(target, conflict)) == "preserve");
                    Check(Directory.EnumerateFileSystemEntries(target).Count() == 1);
                }
                var invalid = Path.Combine(temporary, "invalid"); Directory.CreateDirectory(invalid);
                Throws<ArgumentException>(() => Starter.Integrate(invalid, "dist", "bad-version"));
                Throws<InvalidDataException>(() => Starter.Integrate(invalid, "../outside", "0.1.0-dev"));
                Check(!Directory.EnumerateFileSystemEntries(invalid).Any());
                Passed("integration conflicts and invalid inputs produce no partial host");

                var configs = Path.Combine(root, "config"); Directory.CreateDirectory(configs);
                foreach (var rid in new[] { "win-x64", "linux-x64", "osx-arm64" })
                    File.WriteAllText(Path.Combine(configs, rid + ".json"), Config(rid));
                // This evaluation-only project needs neither packages nor platform execution.
                File.WriteAllText(Path.Combine(root, "src-netwiv/App.csproj"), """
                    <Project>
                      <PropertyGroup>
                        <NetWivConfigPath>$(NetWivApplicationRoot)/config/$(RuntimeIdentifier).json</NetWivConfigPath>
                        <NetWivConfigPath Condition="'$(Configuration)' == 'Debug'">$(NetWivApplicationRoot)/config/debug.json</NetWivConfigPath>
                      </PropertyGroup>
                    </Project>
                    """);
                foreach (var rid in new[] { "win-x64", "linux-x64", "osx-arm64" })
                {
                    var selected = await ProjectConfiguration.LoadAsync(root, rid);
                    Check(selected.Application.Name == rid);
                    Check(selected.ApplicationDirectory == root);
                    Check(selected.ConfigurationPath == Path.Combine(configs, rid + ".json"));
                    Check(DesktopConfiguration.ResolveChild(root, selected.AssetsDirectory) == Path.Combine(root, "dist"));
                }
                var explicitFile = Path.Combine(configs, "explicit.json"); File.WriteAllText(explicitFile, Config("explicit"));
                Check((await ProjectConfiguration.LoadAsync(root, "win-x64", "config/explicit.json")).Application.Name == "explicit");
                File.WriteAllText(Path.Combine(configs, "debug.json"), Config("debug"));
                Check((await ProjectConfiguration.LoadAsync(root, "win-x64", buildConfiguration: "Debug")).Application.Name == "debug");
                Passed("RID-conditioned MSBuild selection and explicit config keep the frontend application root");
                File.WriteAllText(explicitFile, "{\"schemaVersion\":1,\"unknown\":true}");
                await ThrowsAsync<JsonException>(() => ProjectConfiguration.LoadAsync(root, "win-x64", explicitFile));
                File.WriteAllText(explicitFile, "{\"schemaVersion\":1,\"application\":{\"name\":\"first\",\"name\":\"second\"}}");
                await ThrowsAsync<InvalidDataException>(() => ProjectConfiguration.LoadAsync(root, "win-x64", explicitFile));
                File.WriteAllText(Path.Combine(configs, "win-x64.json"), "{}");
                await ThrowsAsync<InvalidDataException>(() => ProjectConfiguration.LoadAsync(root, "win-x64"));
                await ThrowsAsync<InvalidDataException>(() => ProjectConfiguration.LoadAsync(root, "win-x64", "../outside.json"));
                File.WriteAllText(explicitFile, "{\"schemaVersion\":1,\"project\":\"Other.csproj\"}");
                File.WriteAllText(Path.Combine(root, "Other.csproj"), "<Project/>");
                await ThrowsAsync<InvalidDataException>(() => ProjectConfiguration.LoadAsync(root, "win-x64", explicitFile));
                Passed("invalid or escaping selected files never fall back to the default configuration");
            }
            if (args.Contains("--hot-reload"))
            {
                await HotReloadAsync();
                await ContractHotReloadTests.RunAsync(temporary, RepositoryRoot());
                Passed("IPC update exports frontend contracts and re-registers changed endpoints");
                await WebAssetHotReloadTests.RunAsync(temporary, RepositoryRoot());
                Passed("isolated and static CSS edits keep an app serving its own Razor UI running");
            }
            if (args.Contains("--workflow-consumer") || args.Contains("--workflow-managed"))
            {
                var app = Path.Combine(temporary, "integrated consumer"); Directory.CreateDirectory(Path.Combine(app, "dist"));
                File.WriteAllText(Path.Combine(app, "frontend-sentinel.txt"), "preserve frontend");
                var feed = Option("--package-feed");
                Starter.Integrate(app, "dist", Option("--package-version") ?? ToolchainCli.CurrentPackageVersion, feed is null ? RepositoryRoot() : null, feed);
                var host = Path.Combine(app, "src-netwiv");
                foreach (var file in Directory.EnumerateFiles(Path.Combine(host, "frontend"), "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(app, "dist", Path.GetRelativePath(Path.Combine(host, "frontend"), file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(file, target);
                }
                prepareDesktopFixture(app, host, Path.Combine(app, "dist"));
                Directory.CreateDirectory(Path.Combine(app, "config"));
                var selected = Path.Combine(app, "config", "native.json");
                File.WriteAllText(selected, "{\"schemaVersion\":1,\"project\":\"src-netwiv/App.csproj\",\"assetsDirectory\":\"dist\",\"application\":{\"name\":\"Selected integration\",\"version\":\"2.3.4\"}}");
                foreach (var aot in args.Contains("--workflow-managed") ? new[] { false } : new[] { false, true })
                {
                    var arguments = new List<string> { typeof(ToolchainCli).Assembly.Location, "build", "--directory", app, "--config", selected };
                    if (aot) arguments.Add("--aot");
                    using var buildTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = arguments.ToArray() }, app, buildTimeout.Token);
                    var output = Path.Combine(app, "artifacts", ToolchainCli.HostRid(), aot ? "aot" : "managed");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    await ProcessRunner.RunAsync(new() { FileName = Path.Combine(output, OperatingSystem.IsWindows() ? "App.exe" : "App") }, app, timeout.Token);
                    if (OperatingSystem.IsWindows())
                    {
                        var version = FileVersionInfo.GetVersionInfo(Path.Combine(output, "App.exe"));
                        Check(version.ProductName == "Selected integration" && version.FileVersion == "2.3.4.0");
                    }
                    Check(File.ReadAllText(Path.Combine(app, "frontend-sentinel.txt")) == "preserve frontend");
                    if (feed is not null)
                    {
                        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(host, "obj/project.assets.json")));
                        var folders = assets.RootElement.GetProperty("packageFolders").EnumerateObject().Select(item => Path.GetFullPath(item.Name).TrimEnd(Path.DirectorySeparatorChar)).ToArray();
                        Check(folders.Length == 1 && folders[0] == Path.Combine(app, ".netwiv/packages").Replace('/', Path.DirectorySeparatorChar));
                    }
                    Passed("integrated " + (aot ? "AOT" : "managed") + " consumer executes actual frontend IPC");
                }
            }
            if (args.Contains("--dev-aot") || args.Contains("--dev-managed"))
            {
                if (Option("--package-feed") is { } feed && !args.Contains("--isolated-watcher"))
                {
                    var version = Option("--package-version") ?? ToolchainCli.CurrentPackageVersion;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                    await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = [typeof(Program).Assembly.Location, "--child", "watcher", Path.GetFullPath(feed), version, args.Contains("--dev-aot") ? "--dev-aot" : "--dev-managed"] }, temporary, timeout.Token);
                    count += args.Contains("--dev-aot") ? 2 : 1;
                }
                else
                {
                    await WatchAsync(false);
                    if (args.Contains("--dev-aot")) await WatchAsync(true);
                }
            }
            return count;

            string? Option(string key)
            {
                var index = Array.IndexOf(args, key); return index < 0 ? null : PathOption(index + 1);
                string PathOption(int value) => value < args.Length ? args[value] : throw new ArgumentException(key + " requires a value.");
            }
            void Passed(string name) { count++; Console.WriteLine("PASS: " + name); }

            // A polling reader must not prevent the watched process from opening its output on Windows.
            static string ReadWatcherOutput(string file)
            {
                using var reader = new StreamReader(File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                return reader.ReadToEnd();
            }

            async Task HotReloadAsync()
            {
                var app = Path.Combine(temporary, "live edit");
                Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
                Directory.CreateDirectory(Path.Combine(app, ".netwiv"));
                var reserved = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                reserved.Start();
                var url = "http://127.0.0.1:" + ((System.Net.IPEndPoint)reserved.LocalEndpoint).Port + "/";
                reserved.Stop();
                var serverPid = Path.Combine(temporary, "hmr-server.pid");
                File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    devServer = new { command = new { fileName = "dotnet", arguments = new[] { typeof(Program).Assembly.Location, "--child", "server", url, serverPid, serverPid + ".child" } }, readyUrl = url }
                }));
                File.WriteAllText(Path.Combine(app, "App.csproj"), """
                    <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>
                    <OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>
                    """);
                File.WriteAllText(Path.Combine(app, "Program.cs"), """
                    var identity = Guid.NewGuid().ToString();
                    while (true) {
                        File.WriteAllText(Path.Combine(".netwiv", State.Value()), identity);
                        await Task.Delay(200);
                    }
                    """);
                var source = Path.Combine(app, "State.cs");
                File.WriteAllText(source, """static class State { public static string Value() => "first"; }""");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var running = ToolchainCli.RunAsync(["dev", "--directory", app], timeout.Token);
                try
                {
                    var first = await Read("first");
                    var server = File.ReadAllText(serverPid);
                    // Repeat an unchanged config notification, including the macOS startup case.
                    var config = Path.Combine(app, "netwiv.conf.json");
                    File.WriteAllText(config, File.ReadAllText(config));
                    File.WriteAllText(Path.Combine(app, "View.tsx"), "export default () => <p>live</p>");
                    File.WriteAllText(Path.Combine(app, "View.css"), "p { color: red; }");
                    // The app can start before dotnet watch has loaded its workspace.
                    for (var edit = 0; ; edit++)
                    {
                        File.WriteAllText(source, $$"""static class State { public static string Value() => "second"; } // {{edit}}""");
                        var updated = Path.Combine(app, ".netwiv", "second");
                        for (int poll = 0; poll < 25 && !running.IsCompleted && !File.Exists(updated); poll++)
                            await Task.Delay(100, timeout.Token);
                        if (File.Exists(updated)) break;
                        if (running.IsCompleted) throw new InvalidOperationException("Hot Reload exited before applying an edit.");
                    }
                    Check(await Read("second") == first);
                    Check(File.ReadAllText(serverPid) == server);
                }
                finally { timeout.Cancel(); Check(await running == 130); }
                Passed("frontend and managed edits preserve both host state and development server");

                async Task<string> Read(string name)
                {
                    var file = Path.Combine(app, ".netwiv", name);
                    while (!running.IsCompleted)
                    {
                        await Task.Delay(100, timeout.Token);
                        try { if (File.Exists(file) && ReadWatcherOutput(file) is { Length: 36 } id) return id; }
                        catch (IOException) { }
                    }
                    throw new InvalidOperationException("Hot Reload process exited before applying the update.");
                }
            }

            async Task WatchAsync(bool aot)
            {
                var app = Path.Combine(temporary, aot ? "aot watcher" : "managed watcher");
                var sdk = Path.Combine(RepositoryRoot(), "src", "NetWiv.Desktop.Sdk");
                string Xml(string value) => System.Security.SecurityElement.Escape(value)!;
                var feed = Option("--package-feed");
                var version = Option("--package-version");
                if (feed is not null)
                {
                    var packageVersion = version ?? throw new ArgumentException("Package watcher checks require --package-version.");
                    Starter.Create(app, packageVersion, source: feed);
                    File.WriteAllText(Path.Combine(app, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><PackageReference Include=\"NetWiv.Desktop.Sdk\" Version=\"" + Xml(packageVersion) + "\" PrivateAssets=\"all\"/><PackageReference Include=\"NetWiv.Desktop\" Version=\"" + Xml(packageVersion) + "\"/></ItemGroup></Project>");
                }
                else
                {
                    Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
                    File.WriteAllText(Path.Combine(app, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"" + Xml(Path.Combine(sdk, "buildTransitive/NetWiv.Desktop.Sdk.props")) + "\"/><PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><ProjectReference Include=\"" + Xml(Path.Combine(sdk, "NetWiv.Desktop.Sdk.csproj")) + "\" ReferenceOutputAssembly=\"false\" GlobalPropertiesToRemove=\"RuntimeIdentifier;SelfContained;PublishAot\"/><ProjectReference Include=\"" + Xml(Path.Combine(RepositoryRoot(), "src/NetWiv.Desktop/NetWiv.Desktop.csproj")) + "\"/></ItemGroup><Import Project=\"" + Xml(Path.Combine(sdk, "buildTransitive/NetWiv.Desktop.Sdk.targets")) + "\"/></Project>");
                }
                var reservedPort = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                reservedPort.Start();
                var url = "http://127.0.0.1:" + ((System.Net.IPEndPoint)reservedPort.LocalEndpoint).Port + "/";
                reservedPort.Stop();
                var serverPid = Path.Combine(temporary, (aot ? "aot" : "managed") + "-server.pid");
                var serverChildPid = serverPid + ".child";
                File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    beforeBuild = new { fileName = "dotnet", arguments = new[] { typeof(Program).Assembly.Location, "--child", "assets", Path.Combine(app, "wwwroot/generated.txt") } },
                    devServer = new { command = new { fileName = "dotnet", arguments = new[] { typeof(Program).Assembly.Location, "--child", "server", url, serverPid, serverChildPid } }, readyUrl = url }
                }));
                var launched = Path.Combine(temporary, aot ? "aot-launches" : "managed-launches");
                var source = Path.Combine(app, "Program.cs");
                var literal = JsonSerializer.Serialize(launched);
                string Program(int generation) => "#if !DEBUG\n#error Development must use Debug semantics\n#endif\n" +
                    "if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported != " + (aot ? "false" : "true") + ") return 8;\n" +
                    "if (Environment.GetEnvironmentVariable(\"NETWIV_DESKTOP_DEV_URL\") != " + JsonSerializer.Serialize(url) + ") return 9;\n" +
                    "File.AppendAllText(" + literal + ", \"" + generation + " \" + Environment.ProcessId + \"\\n\"); await Task.Delay(Timeout.Infinite); return 0;";
                File.WriteAllText(source, Program(1));
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                var command = new List<string> { "dev", "--directory", app, aot ? "--aot" : "--no-hot-reload" };
                var originalError = Console.Error;
                using var errors = new BuildFailureWriter(originalError);
                Console.SetError(errors);
                var running = ToolchainCli.RunAsync(command.ToArray(), timeout.Token);
                var pids = new List<int>();
                try
                {
                    await WaitFor(1);
                    // The server publishes both PIDs before it starts accepting readiness probes.
                    pids.Add(int.Parse(File.ReadAllText(serverPid))); pids.Add(int.Parse(File.ReadAllText(serverChildPid)));
                    Directory.CreateDirectory(Path.Combine(app, ".netwiv/packages"));
                    File.WriteAllText(Path.Combine(app, ".netwiv/packages/ignored.txt"), "ignored cache change");
                    var held = Path.Combine(app, "bin", "held.cs");
                    File.Move(source, held);
                    await errors.Failed.Task.WaitAsync(timeout.Token);
                    await WaitForExit(pids[0], timeout.Token);
                    Check(ReadLaunches().Length == 1);
                    File.WriteAllText(held, Program(2));
                    File.Move(held, source);
                    await WaitFor(2);
                    errors.Failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    File.WriteAllText(source, "invalid C# source");
                    await errors.Failed.Task.WaitAsync(timeout.Token);
                    Check(ReadLaunches().Length == 2);
                    File.WriteAllText(source, Program(3));
                    var previous = await WaitFor(3);
                    using var original = Process.GetProcessById(previous);
                    File.WriteAllText(source, Program(4));
                    var replacement = await WaitFor(4);
                    await original.WaitForExitAsync(timeout.Token);
                    Check(previous != replacement && ReadLaunches().Length == 4);
                }
                finally { timeout.Cancel(); try { await running; } finally { Console.SetError(originalError); } }
                Check(await running == 130);
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await Task.WhenAll(pids.Select(pid => WaitForExit(pid, cleanup.Token)));
                if (feed is not null)
                {
                    using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(app, "obj/project.assets.json")));
                    var folders = assets.RootElement.GetProperty("packageFolders").EnumerateObject().Select(item => Path.GetFullPath(item.Name).TrimEnd(Path.DirectorySeparatorChar)).ToArray();
                    Check(folders.Length == 1 && folders[0] == Path.Combine(app, ".netwiv/packages").Replace('/', Path.DirectorySeparatorChar));
                    Check(assets.RootElement.GetProperty("libraries").GetProperty("NetWiv.Desktop.Sdk/" + version).GetProperty("type").GetString() == "package");
                }
                Passed((feed is null ? "source " : "packaged ") + (aot ? "AOT" : "managed") + " real watcher uses Debug/readiness, handles moves into/out of ignored output, rejects stale builds, repairs and cancels app/server/child processes");

                string[] ReadLaunches()
                {
                    var text = ReadWatcherOutput(launched);
                    // Only a newline commits the PID. A partial number can also parse as an integer.
                    return text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries);
                }

                async Task<int> WaitFor(int generation)
                {
                    var changed = System.Threading.Channels.Channel.CreateBounded<bool>(1);
                    using var watcher = new FileSystemWatcher(temporary, Path.GetFileName(launched));
                    watcher.Created += (_, _) => changed.Writer.TryWrite(true);
                    watcher.Changed += (_, _) => changed.Writer.TryWrite(true);
                    watcher.Error += (_, error) => changed.Writer.TryComplete(error.GetException());
                    watcher.EnableRaisingEvents = true;
                    while (true)
                    {
                        if (running.IsCompleted) throw new InvalidOperationException("The watcher exited before the expected generation.");
                        if (File.Exists(launched))
                        {
                            var lines = ReadLaunches();
                            if (lines.Length >= generation)
                            {
                                var parts = lines[generation - 1].Split(' ');
                                if (lines.Length != generation || parts.Length != 2 ||
                                    parts[0] != generation.ToString() || !int.TryParse(parts[1], out var pid))
                                    throw new InvalidOperationException("Unexpected development application launch.");
                                pids.Add(pid);
                                return pid;
                            }
                        }
                        await changed.Reader.ReadAsync(timeout.Token);
                    }
                }

                static async Task WaitForExit(int pid, CancellationToken cancellation)
                {
                    Process process;
                    try { process = Process.GetProcessById(pid); }
                    catch (ArgumentException) { return; }
                    using (process) await process.WaitForExitAsync(cancellation);
                }
            }
        }
        finally
        {
            if (Path.GetDirectoryName(temporary) != FixturePaths.TemporaryBase) throw new InvalidOperationException("Unexpected workflow fixture directory.");
            for (var attempt = 0; ; attempt++)
            {
                try { Directory.Delete(temporary, recursive: true); break; }
                catch (IOException) when (attempt < 149) { await Task.Delay(100); }
                catch (UnauthorizedAccessException) when (attempt < 149) { await Task.Delay(100); }
            }
        }
    }

    private sealed class BuildFailureWriter(TextWriter inner) : TextWriter
    {
        public TaskCompletionSource Failed { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override System.Text.Encoding Encoding => inner.Encoding;
        public override void WriteLine(string? value)
        {
            inner.WriteLine(value);
            if (value?.Contains("Waiting for a source change.", StringComparison.Ordinal) == true) Failed.TrySetResult();
        }
    }

    private static string Config(string name) => "{\"schemaVersion\":1,\"project\":\"src-netwiv/App.csproj\",\"assetsDirectory\":\"dist\",\"application\":{\"name\":\"" + name + "\"}}";
    private static void Check(bool condition) { if (!condition) throw new InvalidOperationException("CLI workflow assertion failed."); }
    private static void Throws<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
    private static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "NetWiv.sln"))) current = current.Parent;
        return current?.FullName ?? throw new InvalidOperationException("Run workflow checks from a repository build.");
    }
}
