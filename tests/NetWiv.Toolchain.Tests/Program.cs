using System.Diagnostics;
using System.Text.Json;
using NetWiv.Toolchain;

if (args is ["verify", var imagePath])
{
    var payload = File.ReadAllText(imagePath);
    if (payload is not ("busy" or "invalid" or "busy-invalid")) return 2;
    var copy = Path.GetFileName(imagePath).StartsWith(".verify-", StringComparison.Ordinal);
    File.AppendAllText(payload + ".attempt", copy ? "C" : "I");
    if (copy && payload == "busy") return 0;
    var busy = !copy && payload != "invalid";
    Console.Error.WriteLine("hdiutil: verify failed - " + (busy ? "Resource temporarily unavailable" : "Invalid checksum"));
    return 1;
}

if (args.Length > 0 && args[0] == "--child")
{
    if (args[1] == "cli") return await ToolchainCli.RunAsync(args[2..]);
    if (args[1] == "watcher")
    {
        var passed = await CliWorkflowTests.RunAsync(["--package-feed", args[2], "--package-version", args[3], args[4], "--isolated-watcher"],
            (_, _, _) => throw new InvalidOperationException("The watcher fixture must not create a native GUI consumer."));
        Console.WriteLine($"PASS {passed}: isolated package watcher checks");
        return 0;
    }
    if (args[1] == "isolated-build")
    {
        if (Environment.GetEnvironmentVariable("NUGET_PACKAGES") != args[3]) return 31;
        await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = args[4..] }, args[2], default);
        return 0;
    }
    if (args[1] == "server") return await CliWorkflowTests.RunServerAsync(args[2], args[3], args[4]);
    if (args[1] == "args")
    {
        if (!args.Skip(2).SequenceEqual(new[] { "two words", "quote\"inside", "trailing\\", "$(literal)", "" })) return 7;
        return 0;
    }
    if (args[1] == "exit") return 17;
    if (args[1] == "hot-frontend")
    {
        using var contract = JsonDocument.Parse(File.ReadAllText(Path.Combine("generated", "endpoints.schema.json")));
        File.WriteAllText(Path.Combine(".netwiv", "frontend-id"), contract.RootElement.GetProperty("endpoints")[0].GetProperty("id").GetString());
        var text = File.Exists("theme.txt") ? File.ReadAllText("theme.txt") : "initial";
        File.WriteAllText(Path.Combine("wwwroot", "test.txt"), text);
        if (text != "incomplete") return 0;
        File.WriteAllText(Path.Combine(".netwiv", "build-failed"), Guid.NewGuid().ToString("N"));
        return 17;
    }
    if (args[1] == "frontend")
    {
        using var contract = JsonDocument.Parse(File.ReadAllText(args[2]));
        return contract.RootElement.GetProperty("endpoints")[0].GetProperty("id").GetString() == "greet" ? 0 : 9;
    }
    if (args[1] == "assets") { File.WriteAllText(args[2], "synthetic generated assets"); return 0; }
    if (args[1] == "wait")
    {
        using var ready = new System.IO.Pipes.NamedPipeClientStream(".", args[2], System.IO.Pipes.PipeDirection.Out);
        ready.Connect(30000);
        using (var writer = new BinaryWriter(ready))
        {
            writer.Write(int.Parse(args[3]));
            writer.Write(Environment.ProcessId);
        }
        await Task.Delay(Timeout.Infinite);
    }
    if (args[1] == "tree")
    {
        using var child = ProcessRunner.Start(new() { FileName = "dotnet", Arguments = [typeof(Program).Assembly.Location, "--child", "wait", args[2], Environment.ProcessId.ToString()] }, Environment.CurrentDirectory);
        await Task.Delay(Timeout.Infinite);
    }
    return 1;
}

// Focused fixture mode: permission/plugin consumers and console dev watchers, without desktop publishing.
if (args.Contains("--headless-consumers-only"))
{
    if (!args.Any(argument => argument is "--plugin-install-consumer" or "--permissions-consumer" or "--dev-managed" or "--dev-aot"))
        throw new ArgumentException("--headless-consumers-only requires a permission, installed-plugin or dev watcher consumer.");
    if (args.Contains("--aot-consumer") && !args.Any(argument => argument is "--plugin-install-consumer" or "--permissions-consumer"))
        throw new ArgumentException("Headless --aot-consumer requires a permission or installed-plugin consumer; use --dev-aot for the watcher.");
    for (var index = 0; index < args.Length; index++)
    {
        if (args[index] is "--package-feed" or "--package-version")
        {
            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Headless option " + args[index] + " requires a nonempty value, not another flag.");
            index++;
            continue;
        }
        if (args[index] is not ("--headless-consumers-only" or "--plugin-install-consumer" or "--permissions-consumer" or "--dev-managed" or "--dev-aot" or "--aot-consumer"))
            throw new ArgumentException("The headless fixture mode does not run " + args[index] + ". Run that gate separately.");
    }
}

if (args.Contains("--linux-upgrade-recovery") && (!OperatingSystem.IsLinux() || !args.Contains("--desktop-packages") || !args.Contains("--linux-packages") ||
    args.Any(argument => argument is "--cli-utilities-only" or "--linux-metadata-only" or "--workflow-only")))
    throw new ArgumentException("--linux-upgrade-recovery requires the Linux --desktop-packages --linux-packages fixture.");

var directory = Path.Combine(FixturePaths.TemporaryBase, "nw-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
var count = 0;
var completed = false;
var packageFeed = Option("--package-feed") is { } feed ? Path.GetFullPath(feed) : null;
var packageVersion = Option("--package-version") ?? ToolchainCli.CurrentPackageVersion;
if (args.Contains("--installed-init-consumer") && packageFeed is null) throw new ArgumentException("--installed-init-consumer requires --package-feed.");
try
{
    if (args.Contains("--headless-consumers-only"))
        await TestAsync("headless fixture rejects empty, missing and conflicting selections before running consumers", async () =>
        {
            var invalid = new (string[] Arguments, string Error)[]
            {
                (["--headless-consumers-only"], "requires a permission, installed-plugin or dev watcher consumer"),
                (["--headless-consumers-only", "--permissions-consumer", "--workflow-only"], "does not run --workflow-only"),
                (["--headless-consumers-only", "--permissions-consumer", "--package-version", "--workflow-only"], "Headless option --package-version requires a nonempty value"),
                (["--headless-consumers-only", "--permissions-consumer", "--package-feed"], "Headless option --package-feed requires a nonempty value"),
                (["--headless-consumers-only", "--permissions-consumer", "--package-version", ""], "Headless option --package-version requires a nonempty value")
            };
            foreach (var test in invalid)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var result = await CaptureDotNetAsync(directory, [typeof(Program).Assembly.Location, ..test.Arguments], timeout.Token);
                Assert(result.ExitCode != 0 && result.Output.Contains(test.Error, StringComparison.Ordinal));
                Assert(!result.Output.Contains("PASS", StringComparison.Ordinal));
            }
        });
    if (args.Contains("--cli-utilities-only"))
    {
        count = await CliUtilityConsumerTests.RunAsync(directory, RepositoryRoot(), args.Contains("--aot-consumer"), Option("--bash"),
            Option("--zsh"), Option("--fish"), Option("--elvish"), Option("--powershell"));
        completed = true;
        Console.WriteLine($"PASS {count}: actual CLI utility consumers");
        return 0;
    }
    if (args.Contains("--linux-metadata-only"))
    {
        await LinuxPackageMetadataTests.RunAsync(directory, Option("--appimage-runtime") ?? throw new ArgumentException("--linux-metadata-only requires --appimage-runtime."));
        completed = true;
        return 0;
    }
    var selected = args.Contains("--selected-consumers");
    if (selected && !args.Contains("--workflow-consumer") && !args.Contains("--dev-aot"))
        throw new ArgumentException("--selected-consumers requires --workflow-consumer or --dev-aot.");
    if (!selected)
    {
        count += PermissionCommandTests.Run();
        count += LinuxPackageMetadataTests.RunPortableChecks();
    }
    if (!selected || packageFeed is not null)
        count += await UnixLinkerTests.RunAsync(directory, packageFeed, packageVersion);
    count += await CliWorkflowTests.RunAsync(args, (root, host, assets) => PrepareDesktopPackageFixture(root, host, assets));
    if (args.Contains("--workflow-only"))
    {
        completed = true;
        Console.WriteLine($"PASS {count}: focused CLI workflow checks");
        return 0;
    }
    if (!selected)
    {
        count += DeploymentResourceTests.Run(directory);
        count += DeploymentPayloadTests.Run(directory);
        await TestAsync("DMG cleanup follows the attached image through unmount and ejection", DmgMountTests.CheckAsync);
        await TestAsync("IPC audit distinguishes virtual defaults from build paths", async () =>
        {
            var input = Directory.CreateDirectory(Path.Combine(directory, "virtual-paths")).FullName;
            var contract = Path.Combine(directory, "virtual-contract.json");
            File.WriteAllText(contract, """{"version":1,"opaque":false,"fingerprint":"0000000000000000000000000000000000000000000000000000000000000000","commands":{},"events":{},"fields":{}}""");
            Task<int> Audit() => ToolchainCli.RunAsync(["audit", "--published", input, "--contract", contract, "--strict"]);
            const string home = """{PWD:"/",HOME:"/home/web_user",LANG:lang}""";
            const string desktop = @"C:\Users\WDAGUtilityAccount\Desktop";
            var js = Path.Combine(input, "worker.mjs");
            var binary = Path.Combine(input, "app.exe");
            File.WriteAllText(js, home);
            File.WriteAllBytes(binary, [.. BitConverter.GetBytes(desktop.Length), .. System.Text.Encoding.Unicode.GetBytes(desktop), 0, 0]);
            Assert(await Audit() == 0);
            File.WriteAllText(js, "HOME:\"/home/web_user\"");
            File.WriteAllBytes(binary, [.. BitConverter.GetBytes(desktop.Length), .. System.Text.Encoding.Unicode.GetBytes(desktop)[..^1], 42]);
            Assert(await Audit() == 0);
            File.WriteAllBytes(binary, [.. BitConverter.GetBytes(desktop.Length), .. System.Text.Encoding.Unicode.GetBytes(desktop + @"\source")]);
            Assert(await Audit() == 1);
            File.WriteAllBytes(binary, System.Text.Encoding.Unicode.GetBytes(desktop));
            Assert(await Audit() == 0);
            foreach (var path in new[] { "/home/web_user", "/home/user/src", "NOTHOME:\"/home/web_user\"",
                "HOME:\"/home/web_user2\"", "HOME:\"/home/web_user/file\"", "sourceMappingURL=bundle.map" })
            {
                File.WriteAllText(js, home + ";" + path);
                Assert(await Audit() == 1);
            }
            File.WriteAllText(js, home);
            // The official macOS runtime contains source locations of its own build.
            const string agent = "/Users/runner/work/1/s/src/";
            foreach (var path in new[] { "runtime/src/coreclr/vm/threads.cpp", "coreclr/jit/morph.cpp", "native/libs/System.Security.Cryptography.Native/pal_ssl.c" })
            {
                File.WriteAllBytes(binary, System.Text.Encoding.UTF8.GetBytes("\0" + agent + path + "\0"));
                Assert(await Audit() == 0);
            }
            foreach (var path in new[] { "\0/Users/example/src/app.c\0", "\0" + agent + "app/main.c\0", "\0" + agent + "runtime/app.c\0", "\0/Users/runner/work/app/app/src/coreclr/main.c\0",
                "x" + agent + "coreclr/jit/morph.cpp\0", "\0" + agent + "coreclr/jit/morph.cpp\0/Users/example/src/app.c\0", "\0" + agent + "coreclr/../../../../../example/app.c\0" })
            {
                File.WriteAllBytes(binary, System.Text.Encoding.UTF8.GetBytes(path));
                Assert(await Audit() == 1);
            }
            File.WriteAllBytes(binary, System.Text.Encoding.Unicode.GetBytes(agent + "coreclr/jit/morph.cpp"));
            Assert(await Audit() == 1);
            foreach (var path in new[] { desktop + "2", desktop + @"\file", @"D:\Users\WDAGUtilityAccount\Desktop",
                @"C:\Users\Example\Desktop", "prefix" + desktop, desktop + "\0" + @"C:\Users\Example" })
            {
                File.WriteAllBytes(binary, System.Text.Encoding.Unicode.GetBytes(path));
                Assert(await Audit() == 1);
            }
        });
        await TestAsync("IPC audit distinguishes a stored key from an exposed wire mapping", async () =>
        {
            var input = Directory.CreateDirectory(Path.Combine(directory, "key-audit")).FullName;
            var contract = Path.Combine(directory, "keys.json");
            File.WriteAllText(contract, """
                {"version":2,"opaque":true,"fingerprint":"0000000000000000000000000000000000000000000000000000000000000000",
                 "commands":{"searchAll":"search-wire"},"events":{},"fields":{"displayTitle":"abcdefghijklmnopqrstuv"},
                 "arguments":{"searchAll":{"limit":"ABCDEFGHIJKLMNOPQRSTUV"}},
                 "logicalKeys":{"abcdefghijklmnopqrstuv":"displayTitle","ABCDEFGHIJKLMNOPQRSTUV":"limit"}}
                """);
            var item = Path.Combine(input, "app.js");
            string[] arguments = ["audit", "--published", input, "--contract", contract, "--strict"];
            File.WriteAllText(item, """localStorage.getItem("displayTitle"); use(data.abcdefghijklmnopqrstuv)""");
            Assert(await ToolchainCli.RunAsync(arguments) == 0);
            File.WriteAllText(item, """const bad = { displayTitle: "abcdefghijklmnopqrstuv" }""");
            Assert(await ToolchainCli.RunAsync(arguments) == 1);
            File.WriteAllText(item, """{"abcdefghijklmnopqrstuv":"displayTitle"}""", System.Text.Encoding.Unicode);
            Assert(await ToolchainCli.RunAsync(arguments) == 1);
            File.WriteAllText(item, """const separate = { otherdisplayTitle: "abcdefghijklmnopqrstuv" }""");
            var requests = Path.Combine(input, "requests.json");
            File.WriteAllText(requests, """[{"endpoint":"another","args":{"limit":5}}]""");
            Assert(await ToolchainCli.RunAsync(arguments) == 0);
            File.WriteAllText(requests, """[{"endpoint":"search-wire","args":{"limit":5}}]""");
            Assert(await ToolchainCli.RunAsync(arguments) == 1);
        });
        await TestAsync("IPC audit inspects frozen strings, archives and stale builds", async () =>
        {
            var input = Directory.CreateDirectory(Path.Combine(directory, "audit")).FullName;
            var contract = Path.Combine(directory, "private.json");
            File.WriteAllText(contract, """{"version":1,"opaque":true,"fingerprint":"0000000000000000000000000000000000000000000000000000000000000000","commands":{"archivePreview":"opaque"},"events":{},"fields":{}}""");
            var policy = PermissionCommands.Author("archivePreview", "deny");
            var explicitGrants = PermissionCommands.Compile(policy, """{"version":1,"commandMembers":{"archivePreview":"archivePreview"}}""");
            Assert(explicitGrants.Contains("DenyLocal(DesktopEndpoints.Commands.@archivePreview)", StringComparison.Ordinal));
            string[] arguments = ["audit", "--published", input, "--contract", contract];
            var item = Path.Combine(input, "app");
            File.WriteAllBytes(item, [.. BitConverter.GetBytes(14), .. System.Text.Encoding.Unicode.GetBytes("archivePreview")[..^1], 42]);
            Assert(await ToolchainCli.RunAsync(arguments) == 0);
            Assert(await ToolchainCli.RunAsync([.. arguments, "--strict"]) == 1);
            File.WriteAllText(item, "opaque");
            Assert(await ToolchainCli.RunAsync([.. arguments, "--strict"]) == 0);
            using (var zip = System.IO.Compression.ZipFile.Open(Path.Combine(input, "bundle.zip"), System.IO.Compression.ZipArchiveMode.Create))
            using (var entry = zip.CreateEntry("scripts/module.js.br").Open())
            using (var compressed = new System.IO.Compression.BrotliStream(entry, System.IO.Compression.CompressionLevel.Optimal))
                compressed.Write("archivePreview"u8);
            Assert(await ToolchainCli.RunAsync([.. arguments, "--strict"]) == 1);
            File.Delete(Path.Combine(input, "bundle.zip"));
            File.WriteAllText(Path.Combine(input, "module.js.map"), "{}");
            Assert(await ToolchainCli.RunAsync([.. arguments, "--strict"]) == 1);
            File.Delete(Path.Combine(input, "module.js.map"));
            File.WriteAllText(Path.Combine(input, "app.deployment.json"), """{"protectedAssets":true}""");
            Assert(await ToolchainCli.RunAsync([.. arguments, "--strict"]) == 1);
        });
        await TestAsync("strict IPC audit verifies loose files, stamp and deployment digest independently", async () =>
        {
            var input = Directory.CreateDirectory(Path.Combine(directory, "loose")).FullName;
            var web = Directory.CreateDirectory(Path.Combine(input, "wwwroot")).FullName;
            var script = Path.Combine(web, "chunk.js");
            var stamp = Path.Combine(web, "ipc.fingerprint");
            var contract = Path.Combine(directory, "loose-contract.json");
            var fingerprint = new string('0', 64);
            File.WriteAllText(contract, JsonSerializer.Serialize(new { version = 1, opaque = true, fingerprint, commands = new { }, events = new { }, fields = new { } }));
            File.WriteAllText(script, "original");
            var hash = AssetPipeline.Inspect(web).Assets.Single().Sha256;
            File.WriteAllText(stamp, JsonSerializer.Serialize(new { fingerprint, files = new Dictionary<string, string> { ["chunk.js"] = hash } }));
            Task<int> Audit() => ToolchainCli.RunAsync(["audit", "--published", input, "--contract", contract, "--strict"]);
            Assert(await Audit() == 0);
            File.WriteAllText(script, "modified");
            Assert(await Audit() == 1);
            File.Delete(script);
            Assert(await Audit() == 1);
            File.WriteAllText(script, "original");
            DeploymentPayload.Write(input, "linux-x64", "none", true, fingerprint, false);
            Assert(await Audit() == 0);
            var extra = Path.Combine(web, "extra.css");
            File.WriteAllText(extra, "main{}");
            Assert(await Audit() == 1);
            File.Delete(extra);
            File.Delete(stamp);
            Assert(await Audit() == 1);
        });
        await TestAsync("white-label publishing specializes the staged bridge and hashes the deployed bytes", () =>
        {
            var app = Path.Combine(directory, "white label starter");
            Starter.Create(app, packageVersion);
            var config = Path.Combine(app, "netwiv.conf.json");
            Assert(!DesktopConfiguration.Load(app).Deployment.WhiteLabel);
            Assert(DesktopConfiguration.Load(app).Application.Name == "NetWiv");
            Assert(File.ReadAllText(Path.Combine(app, "wwwroot", "index.html")).Contains("<title>NetWiv</title>"));
            File.WriteAllText(config, """{"schemaVersion":1,"deployment":{"whiteLabel":true}}""");
            Assert(DesktopConfiguration.Load(app).Application.Name == "App");
            File.WriteAllText(config, """{"schemaVersion":1,"application":{"name":"NetWiv desktop"},"deployment":{"whiteLabel":true}}""");
            Assert(DesktopConfiguration.Load(app).Application.Name == "App");
            File.WriteAllText(config, """{"schemaVersion":1,"application":{"executableName":"MyNetWiv"},"deployment":{"whiteLabel":true}}""");
            Throws<InvalidDataException>(() => DesktopConfiguration.Load(app));
            var source = Path.Combine(app, "wwwroot");
            var target = Path.Combine(app, "out", "wwwroot");
            var sdk = File.ReadAllBytes(Path.Combine(source, "netwiv-desktop.js"));
            AssetPipeline.Stage(source, target, true);
            AssetPipeline.Stage(source, target, true);
            Assert(sdk.SequenceEqual(File.ReadAllBytes(Path.Combine(source, "netwiv-desktop.js"))));
            Assert(!File.ReadAllText(Path.Combine(target, "index.html")).Contains("NetWiv", StringComparison.OrdinalIgnoreCase));
            var staged = File.ReadAllText(Path.Combine(target, "_desktop-bridge.js"));
            Assert(staged.Contains("appweb-desktop/index.js", StringComparison.Ordinal));
            var client = File.ReadAllText(Path.Combine(target, "_desktop-bridge", "index.js"));
            Assert(client.Contains("__APPWEB_DESKTOP__", StringComparison.Ordinal) && client.Contains("appweb:desktop-ready", StringComparison.Ordinal));
            Assert(!client.Contains("netwiv", StringComparison.OrdinalIgnoreCase));
            var manifest = JsonSerializer.Deserialize<AssetManifest>(File.ReadAllText(Path.Combine(app, "out", "app.assets.json")), ConfigurationJsonContext.Default.AssetManifest)!;
            Assert(manifest.Assets.SequenceEqual(AssetPipeline.Inspect(target).Assets));
            var embedded = Path.Combine(app, "embedded", "wwwroot");
            var stamp = Path.Combine(source, "ipc.fingerprint");
            var hashes = AssetPipeline.Inspect(source).Assets.ToDictionary(a => a.Key, a => a.Sha256);
            File.WriteAllText(stamp, JsonSerializer.Serialize(new { fingerprint = "test", files = hashes }));
            AssetPipeline.Stage(source, embedded, true, ipc: true, embedded: true);
            Assert(File.ReadAllText(Path.Combine(embedded, "app.js")).Contains("./appweb-desktop.js", StringComparison.Ordinal));
            Assert(File.ReadAllText(Path.Combine(embedded, "appweb-desktop.js")) == staged);
            Assert(File.ReadAllText(Path.Combine(embedded, "appweb-desktop", "index.js")) == client);
            Assert(IpcAudit.VerifyAssets(embedded, "test") == "test");
            File.Delete(stamp);
            File.WriteAllText(Path.Combine(source, "_desktop-bridge.js"), "user file");
            Throws<InvalidDataException>(() => AssetPipeline.Stage(source, target, true));
            Assert(staged == File.ReadAllText(Path.Combine(target, "_desktop-bridge.js")));
            File.Delete(Path.Combine(source, "_desktop-bridge.js"));
            File.WriteAllText(Path.Combine(source, "my-NetWiv-data.txt"), "user data");
            Throws<InvalidDataException>(() => AssetPipeline.Stage(source, target, true));
            Assert(File.ReadAllText(Path.Combine(source, "my-NetWiv-data.txt")) == "user data");
            return Task.CompletedTask;
        });
        count += MacImageTests.Run(directory);
        await TestAsync("undeclared payload fails before creating bundle output", async () =>
        {
            var app = Path.Combine(directory, "undeclared bundle");
            Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
            File.WriteAllText(Path.Combine(app, "App.csproj"), "<Project/>");
            File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), "{\"schemaVersion\":1}");
            var publish = Path.Combine(app, "published"); Directory.CreateDirectory(publish);
            var output = Path.Combine(app, "bundles");
            try { await DesktopBundler.BundlePublishedAsync(app, ToolchainCli.HostRid(), publish, output); throw new InvalidOperationException("Expected missing deployment metadata to fail."); }
            catch (InvalidDataException exception) when (exception.Message.Contains(DeploymentPayload.ManifestFileName, StringComparison.Ordinal)) { }
            Assert(!Directory.Exists(output));
        });
        count += PluginCommandTests.Run(directory);
        await TestAsync("NativeAOT defaults respect repository and consumer targets, managed builds and explicit versions", async () =>
        {
            var app = Path.Combine(directory, "aot runtime selection");
            Starter.Create(app, packageVersion);
            var consumer = Path.Combine(app, "App.csproj");
            foreach (var project in new[] { consumer, Path.Combine(RepositoryRoot(), "tests", "NetWiv.Desktop.Windows.Smoke", "NetWiv.Desktop.Windows.Smoke.csproj") })
            {
                foreach (var test in new (string Framework, string[] Properties, string Expected)[]
                {
                    ("net8.0", ["-p:PublishAot=true"], "8.0.34"),
                    ("net8.0", ["-p:PublishAot=true", "-p:RuntimeFrameworkVersion=8.0.35"], "8.0.35"),
                    ("net8.0", ["-p:PublishAot=false"], ""),
                    ("net9.0", ["-p:PublishAot=true"], "9.0.23"),
                    ("net10.0", ["-p:PublishAot=true"], "10.0.16"),
                    ("net10.0", ["-p:PublishAot=true", "-p:RuntimeFrameworkVersion=10.0.17"], "10.0.17"),
                    ("net10.0", ["-p:PublishAot=false"], "")
                })
                {
                    var result = await CaptureDotNetAsync(app, ["msbuild", project, "-nologo", "-getProperty:RuntimeFrameworkVersion",
                        "-p:ExcludeRestorePackageImports=true", "-p:TargetFramework=" + test.Framework, ..test.Properties]);
                    if (result.ExitCode != 0 || result.Output.Trim() != test.Expected)
                        throw new InvalidOperationException($"Incorrect restore-time runtime version for {Path.GetFileName(project)} ({test.Framework}). Expected '{test.Expected}'.");
                }
            }
        });
    }
    if (args.Contains("--plugin-install-consumer"))
        await TestAsync("installed plugin source/package lifecycle and removal", () => PluginCommandTests.RunConsumerAsync(directory, RepositoryRoot(), packageFeed, packageVersion, args.Contains("--aot-consumer")));
    if (!selected)
    {
        await TestAsync("permission CLI authors and compiles explicit grants", async () =>
        {
            var policy = Path.Combine(directory, "permissions.json");
            Assert(await ToolchainCli.RunAsync(["permissions", "author", "--endpoint", "greet", "--effect", "allow", "--output", policy]) == 0);
            var source = Path.Combine(directory, "ApplicationPermissions.g.cs");
            Assert(await ToolchainCli.RunAsync(["permissions", "compile", policy, "--output", source]) == 0);
            Assert(File.ReadAllText(source).Contains("permissions.AllowLocal(\"greet\")", StringComparison.Ordinal));
        });
    }
    if (args.Contains("--permissions-consumer"))
        await TestAsync("compiled permission source enforces real runtime dispatch", async () =>
        {
            var app = Path.Combine(directory, "permission consumer"); Directory.CreateDirectory(app);
            const string policy = """
                {"schemaVersion":1,"rules":[{"endpoint":"local","effect":"allow","origin":"local"},
                {"endpoint":"denied","effect":"allow","origin":"local"},{"endpoint":"denied","effect":"deny","origin":"local"},
                {"endpoint":"remote","effect":"allow","origin":"https://trusted.invalid:444/"}]}
                """;
            File.WriteAllText(Path.Combine(app, "ApplicationPermissions.g.cs"), PermissionCommands.Compile(policy));
            using (var input = typeof(Program).Assembly.GetManifestResourceStream("PermissionConsumer.cs")!)
            using (var reader = new StreamReader(input)) File.WriteAllText(Path.Combine(app, "Program.cs"), reader.ReadToEnd());
            var reference = packageFeed is null ? "<ProjectReference Include=\"" + System.Security.SecurityElement.Escape(Path.Combine(RepositoryRoot(), "src", "NetWiv.Desktop", "NetWiv.Desktop.csproj")) + "\"/>"
                : "<PackageReference Include=\"NetWiv.Desktop\" Version=\"" + packageVersion + "\"/>";
            File.WriteAllText(Path.Combine(app, "Permissions.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault></PropertyGroup><ItemGroup>" + reference + "</ItemGroup></Project>");
            WriteNuGetConfiguration(app);
            await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["run", "--project", "Permissions.csproj", "--disable-build-servers", "-c", "Release"] }, app, default);
            if (packageFeed is not null) AssertIsolatedPackages(app);
            if (args.Contains("--aot-consumer"))
            {
                var publish = Path.Combine(app, "aot");
                await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["publish", "Permissions.csproj", "--disable-build-servers", "-c", "Release", "-r", ToolchainCli.HostRid(), "--self-contained", "true", "-p:PublishAot=true", "-o", publish] }, app, default);
                await ProcessRunner.RunAsync(new() { FileName = Path.Combine(publish, OperatingSystem.IsWindows() ? "Permissions.exe" : "Permissions") }, app, default);
            }
        });
    if (args.Contains("--headless-consumers-only"))
    {
        completed = true;
        Console.WriteLine($"PASS {count}: headless permission, plugin and selected dev consumers");
        return 0;
    }
    if (!selected)
    {
        Test("explicit schema and unknown fields", () =>
        {
            File.WriteAllText(Path.Combine(directory, "App.csproj"), "<Project />");
            Directory.CreateDirectory(Path.Combine(directory, "wwwroot"));
            WriteConfig("{\"schemaVersion\":1}");
            Assert(DesktopConfiguration.Load(directory).Project == "App.csproj");
            WriteConfig("{\"schemaVersion\":2}"); Throws<InvalidDataException>(() => DesktopConfiguration.Load(directory));
            WriteConfig("{\"schemaVersion\":1,\"tauri\":{}}"); Throws<JsonException>(() => DesktopConfiguration.Load(directory));
            File.Delete(Path.Combine(directory, "netwiv.conf.json"));
            Directory.CreateDirectory(Path.Combine(directory, "src-tauri"));
            File.WriteAllText(Path.Combine(directory, "src-tauri", "tauri.conf.json"), "{}");
            Throws<FileNotFoundException>(() => DesktopConfiguration.Load(directory));
        });
        Test("configuration rejects path escapes and remote dev origins", () =>
        {
            foreach (var path in new[] { "../App.csproj", "../outside/wwwroot", "C:/outside", "." })
                Throws<InvalidDataException>(() => DesktopConfiguration.ResolveChild(directory, path));
            WriteConfig("{\"schemaVersion\":1,\"devServer\":{\"command\":{\"fileName\":\"node\"},\"readyUrl\":\"https://example.com\"}}");
            Throws<InvalidDataException>(() => DesktopConfiguration.Load(directory));
        });
        Test("deterministic assets, content hashes and stale deletion", () =>
        {
            var source = Path.Combine(directory, "wwwroot");
            File.WriteAllText(Path.Combine(source, "z.js"), "first");
            File.WriteAllText(Path.Combine(source, "index.html"), "<html></html>");
            var first = AssetPipeline.Inspect(source);
            Assert(first.Assets.Select(entry => entry.Key).SequenceEqual(new[] { "index.html", "z.js" }));
            var output = Path.Combine(directory, "output", "wwwroot");
            AssetPipeline.Stage(source, output);
            var manifestPath = Path.Combine(directory, "output", "netwiv.assets.json");
            var manifestBytes = File.ReadAllBytes(manifestPath);
            AssetPipeline.Stage(source, output);
            Assert(manifestBytes.SequenceEqual(File.ReadAllBytes(manifestPath)));
            var scoped = Path.Combine(directory, "bundle.css");
            File.WriteAllText(scoped, ".scope { color: red }");
            AssetPipeline.Stage(source, output, false, scoped, "App.styles.css");
            Assert(File.ReadAllText(Path.Combine(output, "App.styles.css")) == File.ReadAllText(scoped));
            Assert(File.ReadAllText(manifestPath).Contains("App.styles.css", StringComparison.Ordinal));
            Throws<InvalidDataException>(() => AssetPipeline.Stage(source, output, false, scoped, @"..\App.styles.css"));
            Throws<InvalidDataException>(() => AssetPipeline.Stage(source, output, true, scoped, "NetWiv.styles.css"));
            File.WriteAllText(Path.Combine(source, "app.styles.css"), "collision");
            Throws<InvalidDataException>(() => AssetPipeline.Stage(source, output, false, scoped, "App.styles.css"));
            File.Delete(Path.Combine(source, "app.styles.css"));
            AssetPipeline.Stage(source, output);
            Assert(!File.Exists(Path.Combine(output, "App.styles.css")) && manifestBytes.SequenceEqual(File.ReadAllBytes(manifestPath)));
            var timestamp = File.GetLastWriteTimeUtc(Path.Combine(source, "z.js"));
            File.WriteAllText(Path.Combine(source, "z.js"), "other");
            File.SetLastWriteTimeUtc(Path.Combine(source, "z.js"), timestamp);
            Assert(first.Assets[1].Sha256 != AssetPipeline.Inspect(source).Assets[1].Sha256);
            File.Delete(Path.Combine(source, "z.js"));
            AssetPipeline.Stage(source, output);
            Assert(!File.Exists(Path.Combine(output, "z.js")));
            File.Move(Path.Combine(source, "index.html"), Path.Combine(source, "INDEX.HTML"));
            AssetPipeline.Stage(source, output);
            Assert(File.Exists(Path.Combine(output, "INDEX.HTML")));
            Assert(AssetPipeline.Inspect(output).Assets.Single().Key == "INDEX.HTML");
            Directory.CreateDirectory(Path.Combine(source, "pages"));
            File.WriteAllText(Path.Combine(source, "pages", "page.html"), "nested asset");
            AssetPipeline.Stage(source, output);
            Directory.Move(Path.Combine(source, "pages"), Path.Combine(source, "renaming-pages"));
            Directory.Move(Path.Combine(source, "renaming-pages"), Path.Combine(source, "PAGES"));
            AssetPipeline.Stage(source, output);
            Assert(AssetPipeline.Inspect(output).Assets.Any(entry => entry.Key == "PAGES/page.html"));
            Assert(Directory.EnumerateDirectories(output).Select(Path.GetFileName).SequenceEqual(new[] { "PAGES" }));
            Directory.CreateDirectory(Path.Combine(output, "PAGES", "manual-empty"));
            Directory.Move(Path.Combine(source, "PAGES"), Path.Combine(source, "renaming-pages"));
            Directory.Move(Path.Combine(source, "renaming-pages"), Path.Combine(source, "pages"));
            Throws<InvalidDataException>(() => AssetPipeline.Stage(source, output));
            Assert(Directory.Exists(Path.Combine(output, "PAGES", "manual-empty")));
            Throws<InvalidDataException>(() => AssetPipeline.Stage(source, Path.Combine(source, "nested")));
        });
        {
            var source = Path.Combine(directory, "case-assets");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "a.js"), "first");
            File.WriteAllText(Path.Combine(source, "A.js"), "second");
            if (Directory.EnumerateFiles(source).Count() == 2)
                Test("asset keys reject case collisions", () =>
                {
                    Throws<InvalidDataException>(() => AssetPipeline.Inspect(source));
                    var folders = Path.Combine(directory, "case-directories");
                    Directory.CreateDirectory(Path.Combine(folders, "pages"));
                    Directory.CreateDirectory(Path.Combine(folders, "PAGES"));
                    File.WriteAllText(Path.Combine(folders, "pages", "a.js"), "first");
                    File.WriteAllText(Path.Combine(folders, "PAGES", "b.js"), "second");
                    if (Directory.EnumerateDirectories(folders).Count() == 2)
                        Throws<InvalidDataException>(() => AssetPipeline.Inspect(folders));
                    else Console.WriteLine("SKIP: this filesystem cannot represent case-distinct asset directories");
                });
            else
            {
                Assert(AssetPipeline.Inspect(source).Assets.Length == 1);
                Console.WriteLine("SKIP: this filesystem cannot represent case-distinct asset filenames");
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            Test("Unix backslash names cannot escape output cleanup", () =>
            {
                var victim = Path.Combine(directory, "victim");
                File.WriteAllText(victim, "preserve");
                var output = Path.Combine(directory, "malicious-output");
                Directory.CreateDirectory(output);
                File.WriteAllText(Path.Combine(output, victim.Replace('/', '\\')), "malicious key");
                Throws<InvalidDataException>(() => AssetPipeline.Stage(Path.Combine(directory, "wwwroot"), output));
                Assert(File.ReadAllText(victim) == "preserve");
            });
            Test("asset output ancestor links cannot redirect staging", () =>
            {
                var actual = Path.Combine(directory, "actual");
                Directory.CreateDirectory(actual);
                var alias = Path.Combine(directory, "alias");
                Directory.CreateSymbolicLink(alias, actual);
                Throws<InvalidDataException>(() => AssetPipeline.Stage(Path.Combine(directory, "wwwroot"), Path.Combine(alias, "wwwroot")));
                Assert(!Directory.EnumerateFileSystemEntries(actual).Any());
            });
        }
        await TestAsync("subprocess preserves literal argument boundaries", () => ProcessRunner.RunAsync(Child("args", "two words", "quote\"inside", "trailing\\", "$(literal)", ""), directory, default));
        await TestAsync("nonzero subprocess stops the pipeline", async () =>
            await ThrowsAsync<InvalidOperationException>(() => ProcessRunner.RunAsync(Child("exit"), directory, default)));
        await TestAsync("failed frontend hook prevents publishing", async () =>
        {
            WriteConfig(JsonSerializer.Serialize(new { schemaVersion = 1, beforeBuild = new { fileName = "dotnet", arguments = Child("exit").Arguments } }));
            try
            {
                await ToolchainCli.BuildAsync(directory, ToolchainCli.HostRid(), false, false, Path.Combine(directory, "failed-publish"));
                throw new InvalidOperationException("Expected the frontend hook to fail.");
            }
            catch (InvalidOperationException exception) when (exception.Message.Contains("code 17", StringComparison.Ordinal)) { }
            Assert(!Directory.Exists(Path.Combine(directory, "failed-publish")));
        });
        await TestAsync("cancellation terminates the started process tree", async () =>
        {
            var pipe = "tree-" + Guid.NewGuid().ToString("N");
            using var ready = CliWorkflowTests.CreateReadyPipe(pipe);
            using var cancel = new CancellationTokenSource();
            var run = ProcessRunner.RunAsync(Child("tree", pipe), directory, cancel.Token);
            try
            {
                var pids = await CliWorkflowTests.ReadReadyAsync(ready);
                using var root = Process.GetProcessById(pids.Parent);
                using var descendant = Process.GetProcessById(pids.Child);
                cancel.Cancel();
                await ThrowsAsync<OperationCanceledException>(() => run);
                foreach (var process in new[] { root, descendant })
                {
                    // Kill(tree) and the runner wait cover the root; descendants exit asynchronously.
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await process.WaitForExitAsync(deadline.Token); }
                    catch (OperationCanceledException)
                    { throw new InvalidOperationException($"The owned synthetic process (PID {process.Id}) did not exit within five seconds after cancellation."); }
                    Assert(process.HasExited);
                }
            }
            finally
            {
                cancel.Cancel();
                try { await run; } catch (OperationCanceledException) { }
            }
        });
        await TestAsync("invalid publish mode rejected before starting compiler", async () =>
        {
            await ThrowsAsync<ArgumentException>(() => ToolchainCli.BuildAsync(directory, "win-x64", true, true, null));
            await ThrowsAsync<ArgumentException>(() => ToolchainCli.BuildAsync(directory, "osx-x64", false, false, null));
        });
        Test("publish output cannot overwrite application sources or assets", () =>
        {
            var configuration = new DesktopConfiguration { SchemaVersion = 1 };
            Throws<ArgumentException>(() => ToolchainCli.ValidateOutput(directory, configuration, directory));
            Throws<ArgumentException>(() => ToolchainCli.ValidateOutput(directory, configuration, Path.GetDirectoryName(directory)!));
            Throws<ArgumentException>(() => ToolchainCli.ValidateOutput(directory, configuration, Path.Combine(directory, "wwwroot", "publish")));
            ToolchainCli.ValidateOutput(directory, configuration, Path.Combine(directory, "artifacts", "managed"));
        });
        Test("application identity and deployment reject script and path inputs", () =>
        {
            WriteConfig("{\"schemaVersion\":1,\"application\":{\"identifier\":\"../escape\"}}"); Throws<InvalidDataException>(() => DesktopConfiguration.Load(directory));
            WriteConfig("{\"schemaVersion\":1,\"application\":{\"version\":\"1.0.0-legacy\"}}"); Throws<InvalidDataException>(() => DesktopConfiguration.Load(directory));
            WriteConfig("{\"schemaVersion\":1,\"deployment\":{\"resources\":[\"../outside\"]}}"); Throws<InvalidDataException>(() => DesktopConfiguration.Load(directory));
            WriteConfig("{\"schemaVersion\":1,\"deployment\":{\"windows\":{\"workingDirectory\":\"../outside\"}}}"); Throws<InvalidDataException>(() => DesktopConfiguration.Load(directory));
            WriteConfig("{\"schemaVersion\":1,\"application\":{\"integration\":{\"protocols\":[\"BAD:\"]}}}"); Throws<InvalidDataException>(() => DesktopConfiguration.Load(directory));
            WriteConfig("{\"schemaVersion\":1}");
        });
        Test("native package metadata preserves identity and file ownership", () =>
        {
            var configuration = DesktopConfiguration.Load(directory);
            configuration.Application.Name = "Literal $ name & display";
            configuration.Application.Integration.Protocols = ["netwiv-test"];
            configuration.Application.Integration.FileAssociations = [new() { Extension = ".nwtest", MimeType = "application/x-netwiv-test" }];
            var payload = Path.Combine(directory, "package-payload"); Directory.CreateDirectory(Path.Combine(payload, "wwwroot"));
            File.WriteAllText(Path.Combine(payload, "App.exe"), "synthetic package payload");
            File.WriteAllText(Path.Combine(payload, "wwwroot", "index.html"), "synthetic page");
            var nsis = DesktopBundler.RenderNsis(configuration, payload, "App.exe", Path.Combine(directory, "test.exe"));
            Assert(nsis.Contains("Delete \"$INSTDIR\\wwwroot\\index.html\"", StringComparison.Ordinal));
            Assert(!nsis.Contains("RMDir /r", StringComparison.OrdinalIgnoreCase));
            Assert(nsis.Contains("RequestExecutionLevel user", StringComparison.Ordinal));
            Assert(nsis.Contains("${U+24}${U+24}", StringComparison.Ordinal));
            configuration.Application.Name = "Literal & display";
            var wix = System.Xml.Linq.XDocument.Parse(DesktopBundler.RenderMsi(configuration, payload, "App.exe"));
            var product = wix.Descendants().Single(element => element.Name.LocalName == "Product");
            Assert(product.Attribute("Name")!.Value == configuration.Application.Name);
            Assert(wix.Descendants().Count(element => element.Name.LocalName == "File") == 2);
            Assert(wix.Descendants().Single(element => element.Name.LocalName == "Package").Attribute("InstallScope")!.Value == "perUser");
            var plist = DesktopBundler.CreateMacInfoPlist(configuration, "App");
            Assert(plist.Descendants("string").Any(element => element.Value == configuration.Application.Identifier));
            Assert(plist.Descendants("string").Any(element => element.Value == "netwiv-test"));
            Assert(DesktopBundler.DesktopEntry(configuration).Contains("MimeType=application/x-netwiv-test;x-scheme-handler/netwiv-test;", StringComparison.Ordinal));
            var mime = DesktopBundler.SharedMimeInfo(configuration);
            Assert(mime.Descendants().Single(element => element.Name.LocalName == "glob").Attribute("pattern")!.Value == "*.nwtest");
            Assert(mime.Descendants().Single(element => element.Name.LocalName == "comment").Value == configuration.Application.Name);
        });
        await TestAsync("project info exposes configuration without an environment inventory", async () =>
        {
            var previous = Console.Out; using var output = new StringWriter();
            try
            {
                Console.SetOut(output);
                Assert(await ToolchainCli.RunAsync(["info", "--directory", directory]) == 0);
            }
            finally { Console.SetOut(previous); }
            var text = output.ToString();
            Assert(text.Contains("Configuration: schema 1", StringComparison.Ordinal));
            Assert(!text.Contains(directory, StringComparison.Ordinal) && !text.Contains("Architecture:", StringComparison.Ordinal) && !text.Contains("Process:", StringComparison.Ordinal));
        });
        await TestAsync("shell completions advertise independent desktop commands", async () =>
        {
            foreach (var shell in new[] { "bash", "zsh", "fish", "powershell", "elvish" })
            {
                var output = Path.Combine(directory, shell + ".completion");
                Assert(await ToolchainCli.RunAsync(["completions", "--shell", shell, "--output", output]) == 0);
                Assert(File.ReadAllText(output).Contains("bundle", StringComparison.Ordinal));
                Assert(File.ReadAllText(output).Contains("permissions", StringComparison.Ordinal));
                Assert(await ToolchainCli.RunAsync(["completions", "--shell", shell, "--output", output]) == 1);
            }
        });
        await TestAsync("plugin scaffold uses generated registration and explicit permission helpers", async () =>
        {
            var plugin = Path.Combine(directory, "plugin scaffold");
            var arguments = new List<string> { "plugin", "init", plugin, "--name", "Example", "--id", "com.example.plugin", "--version", packageVersion };
            if (args.Contains("--plugin-consumer") && packageFeed is null) arguments.AddRange(["--framework-source", RepositoryRoot()]);
            Assert(await ToolchainCli.RunAsync(arguments.ToArray()) == 0);
            var source = File.ReadAllText(Path.Combine(plugin, "ExamplePlugin.cs"));
            Assert(source.Contains("DesktopEndpoints.Register", StringComparison.Ordinal));
            Assert(source.Contains("plugins.Add(new ExamplePlugin())", StringComparison.Ordinal));
            Assert(source.Contains("public static void AllowLocal", StringComparison.Ordinal));
            Assert(!File.ReadAllText(Path.Combine(plugin, "ExamplePlugin.csproj")).Contains("NetWiv.Core", StringComparison.Ordinal));
            Assert(await ToolchainCli.RunAsync(arguments.ToArray()) == 1);
            if (args.Contains("--plugin-consumer"))
            {
                if (packageFeed is not null) WriteNuGetConfiguration(plugin);
                await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["build", "ExamplePlugin.csproj", "--disable-build-servers", "-c", "Release"] }, plugin, default);
            }
        });
    }
    if (!selected || packageFeed is not null || args.Contains("--consumer") || args.Contains("--publish") || args.Contains("--aot-consumer"))
    {
        Test("starter refuses overwrite and escapes source project paths", () =>
        {
            var app = Path.Combine(directory, "fresh app");
            Starter.Create(app, packageVersion, args.Contains("--consumer") && packageFeed is null ? RepositoryRoot() : null);
            Assert(File.Exists(Path.Combine(app, "App.csproj")));
            Assert(File.Exists(Path.Combine(app, "wwwroot", "app.js")));
            Assert(!File.ReadAllText(Path.Combine(app, "wwwroot", "index.html")).Contains("<script>"));
            Throws<IOException>(() => Starter.Create(app, packageVersion));
        });
    }
    if (!selected)
    {
        await TestAsync("init defaults to .NET 10 and honors explicit compatibility targets", async () =>
        {
            foreach (var target in new[] { "net8.0", "net9.0", "net10.0" })
            {
                var path = Path.Combine(directory, "target-" + target);
                string[] options = target == "net10.0" ? [] : ["--framework", target];
                Assert(await ToolchainCli.RunAsync(["init", path, "--yes", ..options]) == 0);
                var xml = System.Xml.Linq.XDocument.Load(Path.Combine(path, "App.csproj"));
                Assert(xml.Descendants("TargetFramework").Single().Value == target);
            }
        });
        await TestAsync("init source writes scoped local feed configuration", async () =>
        {
            var feed = Path.Combine(directory, "local & feed"); Directory.CreateDirectory(feed);
            var app = Path.Combine(directory, "feed starter");
            Assert(await ToolchainCli.RunAsync(["init", app, "--yes", "--version", packageVersion, "--source", feed]) == 0);
            var config = System.Xml.Linq.XDocument.Load(Path.Combine(app, "NuGet.Config"));
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(app, "dotnet-tools.json")));
            Assert(manifest.RootElement.GetProperty("isRoot").GetBoolean());
            var tool = manifest.RootElement.GetProperty("tools").EnumerateObject().Single();
            Assert(tool.Name == "netwiv.toolchain" && tool.Value.GetProperty("version").GetString() == packageVersion);
            Assert(tool.Value.GetProperty("commands").EnumerateArray().Single().GetString() == "netwiv");
            Assert(config.Descendants("add").Single(element => element.Attribute("key")?.Value == "netwiv").Attribute("value")!.Value == "../local & feed");
            Assert(config.Descendants("package").Any(element => element.Attribute("pattern")?.Value == "NetWiv.*"));
            Assert(File.ReadAllText(Path.Combine(app, "App.csproj")).Contains("Version=\"" + packageVersion + "\"", StringComparison.Ordinal));
            Assert(File.ReadAllText(Path.Combine(app, ".gitignore")).Contains(".netwiv/", StringComparison.Ordinal));
        });
        await TestAsync("icon input rejects non-PNG before creating output", async () =>
        {
            var source = Path.Combine(directory, "invalid-icon.png"); File.WriteAllText(source, "not a PNG");
            var output = Path.Combine(directory, "invalid-icons");
            await ThrowsAsync<InvalidDataException>(() => IconBuilder.GenerateAsync(source, output));
            Assert(!Directory.Exists(output));
        });
    }
    if (args.Contains("--icon-consumer"))
        await TestAsync("icon conversion writes sized PNG, ICO and ICNS assets", async () =>
        {
            var source = Path.Combine(directory, "synthetic-icon.png");
            File.WriteAllBytes(source, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAAAmUlEQVR42u3QQRHAIADAMEAKWhCH6yEjjzUKep373G/82NIBWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDw12Am0s2OO7AAAAAElFTkSuQmCC"));
            var output = Path.Combine(directory, "icons");
            await IconBuilder.GenerateAsync(source, output);
            foreach (var size in new[] { 16, 32, 48, 64, 128, 256, 512, 1024 })
            {
                var png = File.ReadAllBytes(Path.Combine(output, size + "x" + size + ".png"));
                Assert(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) == size);
                Assert(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) == size);
            }
            var ico = File.ReadAllBytes(Path.Combine(output, "application.ico"));
            Assert(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2)) == 1);
            Assert(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4)) == 6);
            var icns = File.ReadAllBytes(Path.Combine(output, "application.icns"));
            Assert(System.Text.Encoding.ASCII.GetString(icns, 0, 4) == "icns");
            Assert(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(icns.AsSpan(4)) == icns.Length);
            var types = new List<string>(); var position = 8;
            while (position < icns.Length)
            {
                types.Add(System.Text.Encoding.ASCII.GetString(icns, position, 4));
                var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(icns.AsSpan(position + 4));
                Assert(length > 8); position = checked(position + length);
            }
            Assert(position == icns.Length && types.SequenceEqual(new[] { "icp4", "icp5", "icp6", "ic07", "ic08", "ic09", "ic10" }));
            await ThrowsAsync<IOException>(() => IconBuilder.GenerateAsync(source, output));
            Assert(ico.SequenceEqual(File.ReadAllBytes(Path.Combine(output, "application.ico"))));
        });
    if (args.Contains("--consumer") || packageFeed is not null)
        await TestAsync("protected Blazor publication serves scoped CSS without a loose web root", async () =>
        {
            var app = Path.Combine(directory, "protected razor");
            var output = Path.Combine(directory, "published razor");
            Starter.Create(app, packageVersion, packageFeed is null ? RepositoryRoot() : null, blazor: true);
            WriteNuGetConfiguration(app);
            File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), """{"schemaVersion":1,"deployment":{"protectAssets":true}}""");
            File.WriteAllText(Path.Combine(app, "Program.cs"), """
                using NetWiv.Desktop.Assets;
                var assets = AssetBundle.FromApplication(typeof(Program).Assembly, AppContext.BaseDirectory);
                var css = await assets.HandleAsync(new(new("netwiv://app/App.styles.css"), "GET", [], default));
                return css.Status == 200 && System.Text.Encoding.UTF8.GetString(css.Body.Span).Contains("main[b-") ? 0 : 1;
                """);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            Task Publish(string selfContained, string target) => ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments =
                ["publish", "App.csproj", "-c", "Release", "-r", ToolchainCli.HostRid(), "--self-contained", selfContained,
                 "--disable-build-servers", "-o", target] }, app, timeout.Token);
            // The macOS runtime contains source paths of its own build. The publish audit has to accept them.
            if (OperatingSystem.IsMacOS()) await Publish("true", output + " with runtime");
            await Publish("false", output);
            Assert(!Directory.Exists(Path.Combine(output, "wwwroot")));
            Assert(!File.Exists(Path.Combine(output, "NuGet.Config")) && !File.Exists(Path.Combine(output, "dotnet-tools.json")));
            await ProcessRunner.RunAsync(new() { FileName = Path.Combine(output, OperatingSystem.IsWindows() ? "App.exe" : "App") }, output, timeout.Token);
        });
    if (args.Contains("--consumer") || packageFeed is not null)
        await TestAsync("fresh generated application compiles with SDK assets", async () =>
        {
            var app = Path.Combine(directory, "fresh app");
            WriteNuGetConfiguration(app);
            var buildArguments = new List<string> { "build", "App.csproj", "--disable-build-servers", "-c", "Release", "-r", ToolchainCli.HostRid() };
            if (packageFeed is null) buildArguments.AddRange(["--packages", Path.Combine(directory, "packages")]);
            if (packageFeed is null) await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = buildArguments.ToArray() }, app, default);
            else
            {
                var sentinel = Path.Combine(directory, "inherited NuGet sentinel");
                var command = Child(["isolated-build", app, sentinel, ..buildArguments]);
                var info = new ProcessStartInfo(command.FileName) { WorkingDirectory = directory, UseShellExecute = false };
                foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
                info.Environment["NUGET_PACKAGES"] = sentinel;
                using var process = Process.Start(info)!;
                await process.WaitForExitAsync();
                Assert(process.ExitCode == 0 && !Directory.Exists(sentinel));
                Console.WriteLine("PASS: inherited NUGET_PACKAGES override cannot replace the isolated package cache");
            }
            AssertIsolatedPackages(app);
            var root = Path.Combine(app, "bin", "Release", "net10.0", ToolchainCli.HostRid());
            Assert(File.Exists(Path.Combine(root, "wwwroot", "index.html")));
            Assert(File.Exists(Path.Combine(root, "netwiv.assets.json")));
            Assert(!Directory.EnumerateFiles(root, "NetWiv.Toolchain*", SearchOption.AllDirectories).Any());
            var frontend = Directory.EnumerateFiles(Path.Combine(app, "obj"), "endpoints.schema.json", SearchOption.AllDirectories).Single();
            using (var schema = JsonDocument.Parse(File.ReadAllText(frontend))) Assert(schema.RootElement.GetProperty("endpoints")[0].GetProperty("id").GetString() == "greet");
            var historical = Path.Combine(app, "obj", "netwiv-generated", "historical"); Directory.CreateDirectory(historical);
            File.WriteAllText(Path.Combine(historical, "Old.g.cs"), "#error Historical compiler output must never compile again.");
            var project = Path.Combine(app, "App.csproj");
            File.WriteAllText(project, File.ReadAllText(project).Replace("</Project>", "<ItemGroup><Compile Include=\"obj/**/netwiv-generated/**/*.cs\"/></ItemGroup></Project>", StringComparison.Ordinal));
            await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = [..buildArguments, "--no-restore"] }, app, default);
            if (OperatingSystem.IsWindows())
            {
                var metadata = FileVersionInfo.GetVersionInfo(Path.Combine(root, "App.exe"));
                Assert(metadata.FileVersion == "1.0.0.0");
                Assert(metadata.ProductName == "NetWiv");
            }
            if (OperatingSystem.IsWindows()) Assert(File.Exists(Path.Combine(root, "WebView2Loader.dll")));
            Assert(!Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any(path =>
                Path.GetFileName(path).Contains("netwiv_native", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(path).Contains("netwiv-native", StringComparison.OrdinalIgnoreCase)));
        });
    if (args.Contains("--consumer") || packageFeed is not null)
        await TestAsync("SDK rejects conflicting explicit assembly names before compilation", async () =>
        {
            var app = Path.Combine(directory, "fresh app");
            var project = Path.Combine(app, "App.csproj");
            var original = File.ReadAllText(project);
            var probe = Path.Combine(app, "AssemblyConflictProbe.cs");
            try
            {
                File.WriteAllText(project, original.Replace("<PropertyGroup>", "<PropertyGroup><AssemblyName>ExistingApp</AssemblyName>", StringComparison.Ordinal));
                File.WriteAllText(probe, "#error Assembly conflict must fail before compilation.");
                var (exitCode, output) = await CaptureDotNetAsync(app, ["build", "App.csproj", "--disable-build-servers", "--no-restore", "-c", "Release", "-r", ToolchainCli.HostRid(), "-p:NetWivApplicationAssemblyName=ConfiguredApp"]);
                Assert(exitCode != 0 && output.Contains("NETWIV001", StringComparison.Ordinal));
                Assert(output.Contains("Remove the explicit AssemblyName property", StringComparison.Ordinal));
                Assert(!output.Contains("CS1029", StringComparison.Ordinal));
                File.Delete(probe);
                File.WriteAllText(project, original.Replace("<PropertyGroup>", "<PropertyGroup><AssemblyName>ConfiguredApp</AssemblyName>", StringComparison.Ordinal));
                await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["build", "App.csproj", "--disable-build-servers", "--no-restore", "-c", "Release", "-r", ToolchainCli.HostRid(), "-p:NetWivApplicationAssemblyName=ConfiguredApp"] }, app, default);
                Assert(File.Exists(Path.Combine(app, "bin", "Release", "net10.0", ToolchainCli.HostRid(), "ConfiguredApp.dll")));
            }
            finally { File.Delete(probe); File.WriteAllText(project, original); }
        });
    if (args.Contains("--consumer") || packageFeed is not null)
        await TestAsync("direct SDK rejects a missing explicitly selected configuration", async () =>
        {
            var app = Path.Combine(directory, "fresh app");
            var (exitCode, output) = await CaptureDotNetAsync(app, ["build", "App.csproj", "--disable-build-servers", "--no-restore", "-c", "Release", "-r", ToolchainCli.HostRid(), "-p:NetWivConfigPath=missing-selected.conf.json"]);
            Assert(exitCode != 0 && output.Contains("Invalid desktop application metadata", StringComparison.Ordinal));
            Assert(output.Contains("missing-selected.conf.json", StringComparison.Ordinal));
        });
    if (packageFeed is not null)
        await TestAsync("packed dotnet tool installs and runs", async () =>
        {
            var tools = Path.Combine(directory, "tools");
            await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["tool", "install", "NetWiv.Toolchain", "--version", packageVersion, "--tool-path", tools,
                "--no-cache", "--configfile", Path.Combine(directory, "fresh app", "NuGet.Config")] }, directory, default);
            var tool = Path.Combine(tools, OperatingSystem.IsWindows() ? "netwiv.exe" : "netwiv");
            await ProcessRunner.RunAsync(new() { FileName = tool, Arguments = ["--help"] }, directory, default);
            if (args.Contains("--dotnet10-only")) await VerifyDotNet10ToolAsync(tool, tools, directory);
        });
    if (args.Contains("--installed-init-consumer"))
      foreach (var whiteLabel in args.Contains("--white-label") ? new[] { false, true } : new[] { false })
        await TestAsync("installed canonical tool integrates and runs a package-only desktop application" + (whiteLabel ? " (white-label)" : ""), async () =>
        {
            var tool = Path.Combine(directory, "tools", OperatingSystem.IsWindows() ? "netwiv.exe" : "netwiv");
            var app = Path.Combine(directory, whiteLabel ? "white label" : "installed tool");
            var assetsDirectory = Path.Combine(app, "dist");
            Directory.CreateDirectory(assetsDirectory);
            Directory.CreateDirectory(Path.Combine(app, "src"));
            const string frontendProject = "{\"name\":\"existing-frontend\",\"private\":true}";
            const string frontendSource = "export const existingFrontend = true;";
            File.WriteAllText(Path.Combine(app, "package.json"), frontendProject);
            File.WriteAllText(Path.Combine(app, "src", "index.js"), frontendSource);
            File.WriteAllText(Path.Combine(assetsDirectory, "existing.txt"), "preserve existing output");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                await ConsumerProcess.RunAsync(new() { FileName = tool, Arguments = ["init", app, "--yes", "--integrate", "--assets", "dist", "--version", packageVersion, "--source", packageFeed!] }, directory, timeout.Token);
            var host = Path.Combine(app, "src-netwiv");
            var project = System.Xml.Linq.XDocument.Load(Path.Combine(host, "App.csproj"));
            await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["tool", "restore"] }, app, default);
            var localTool = await CaptureDotNetAsync(app, ["tool", "run", "netwiv", "--", "--version"]);
            Assert(localTool.ExitCode == 0 && localTool.Output.Trim() == packageVersion);
            Assert(!project.Descendants("ProjectReference").Any());
            Assert(project.Descendants("PackageReference").All(reference => reference.Attribute("Version")?.Value == packageVersion));
            foreach (var file in Directory.EnumerateFiles(Path.Combine(host, "frontend"), "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(assetsDirectory, Path.GetRelativePath(Path.Combine(host, "frontend"), file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(file, target);
            }
            PrepareDesktopPackageFixture(app, host, assetsDirectory);
            if (whiteLabel)
            {
                // Keep the engine version attribute reachable even when NativeAOT trims unused metadata.
                var entry = Path.Combine(host, "Program.cs");
                var source = File.ReadAllText(entry);
                const string builder = "var builder = DesktopApplication.CreateBuilder(backend);";
                Assert(source.Contains(builder, StringComparison.Ordinal));
                File.WriteAllText(entry, source.Replace(builder, $$"""
                    var version = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(DesktopApplication).Assembly);
                            if (version?.InformationalVersion != {{JsonSerializer.Serialize(packageVersion)}}) throw new InvalidOperationException("Unexpected engine version.");
                            {{builder}}
                    """, StringComparison.Ordinal));
                var configuration = Path.Combine(app, "netwiv.conf.json");
                var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(configuration))!;
                json["deployment"]!["whiteLabel"] = true;
                json["deployment"]!["resources"] = new System.Text.Json.Nodes.JsonArray("NOTICE.txt");
                File.WriteAllText(Path.Combine(app, "NOTICE.txt"), "NetWiv attribution");
                File.WriteAllText(configuration, json.ToJsonString());
            }
            // Publish AOT first, before a managed restore can populate the app-local cache.
            foreach (var mode in whiteLabel ? new[] { "aot", "managed", "framework-dependent" } : new[] { "aot", "managed" })
            {
                var aot = mode == "aot";
                var arguments = new List<string> { "build", "--directory", app };
                if (aot) arguments.Add("--aot");
                if (mode == "framework-dependent") arguments.Add("--framework-dependent");
                using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
                    await ConsumerProcess.RunAsync(new() { FileName = tool, Arguments = arguments.ToArray() }, app, timeout.Token);
                using var restored = JsonDocument.Parse(File.ReadAllText(Path.Combine(host, "obj", "project.assets.json")));
                if (aot) AssertAotRestore(restored.RootElement);
                Assert(!restored.RootElement.GetProperty("libraries").EnumerateObject().Any(library => library.Value.GetProperty("type").GetString() == "project"));
                var netwiv = restored.RootElement.GetProperty("libraries").EnumerateObject().Where(library => library.Name.StartsWith("NetWiv.", StringComparison.Ordinal)).ToArray();
                Assert(netwiv.Length > 0 && netwiv.All(library => library.Name.EndsWith("/" + packageVersion, StringComparison.Ordinal)));
                var folders = restored.RootElement.GetProperty("packageFolders").EnumerateObject().Select(folder => Path.GetFullPath(folder.Name).TrimEnd(Path.DirectorySeparatorChar)).ToArray();
                Assert(folders.Length == 1 && string.Equals(folders[0], Path.Combine(app, ".netwiv", "packages"), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                var publish = Path.Combine(app, "artifacts", ToolchainCli.HostRid(), mode + (whiteLabel ? "-white-label" : ""));
                if (whiteLabel)
                {
                    Assert(!Directory.EnumerateFileSystemEntries(publish, "*", SearchOption.AllDirectories)
                        .Any(path => Path.GetFileName(path).Contains("netwiv", StringComparison.OrdinalIgnoreCase)));
                    Assert(File.ReadAllText(Path.Combine(publish, "resources", "NOTICE.txt")) == "NetWiv attribution");
                    Assert(File.Exists(Path.Combine(publish, "app.assets.json")));
                    Assert(File.Exists(Path.Combine(publish, "wwwroot", "_desktop-bridge", "index.js")));
                    WhiteLabel.VerifyExecutable(Path.Combine(publish, OperatingSystem.IsWindows() ? "App.exe" : "App"));
                    Assert(!Directory.EnumerateFileSystemEntries(publish).Any(path => Path.GetExtension(path).ToLowerInvariant() is ".pdb" or ".dbg" or ".dsym"));
                    Assert(DeploymentPayload.Validate(publish, ToolchainCli.HostRid(), whiteLabel: true).Backend != "none");
                }
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                    await ConsumerProcess.RunAsync(new() { FileName = Path.Combine(publish, OperatingSystem.IsWindows() ? "App.exe" : "App") }, publish, timeout.Token);
                Assert(File.ReadAllText(Path.Combine(app, "package.json")) == frontendProject);
                Assert(File.ReadAllText(Path.Combine(app, "src", "index.js")) == frontendSource);
                Assert(File.ReadAllText(Path.Combine(assetsDirectory, "existing.txt")) == "preserve existing output");
                Console.WriteLine("PASS: installed canonical tool init and " + (aot ? "AOT" : mode) + (whiteLabel ? " white-label" : "") + " package-only desktop IPC");
            }
        });
    if (args.Contains("--publish") || args.Contains("--aot-consumer"))
        await TestAsync("generated application publishes through the CLI", async () =>
        {
            var app = Path.Combine(directory, "fresh app");
            var project = Path.Combine(app, "App.csproj");
            File.WriteAllText(project, File.ReadAllText(project).Replace("<PropertyGroup>", "<PropertyGroup><AssemblyName>PackagedApp</AssemblyName>", StringComparison.Ordinal));
            var customAssets = Path.Combine(app, "web;$(literal)");
            Directory.CreateDirectory(customAssets);
            Directory.CreateDirectory(Path.Combine(app, "support data"));
            File.WriteAllText(Path.Combine(app, "support data", "helper.bin"), "declared resource");
            foreach (var file in Directory.EnumerateFiles(Path.Combine(app, "wwwroot"), "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(customAssets, Path.GetRelativePath(Path.Combine(app, "wwwroot"), file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(file, target);
            }
            WriteSyntheticIcon(Path.Combine(app, "application.ico"));
            File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1, assetsDirectory = "web;$(literal)", frontendContractDirectory = "frontend-contract",
                beforeBuild = new { fileName = "dotnet", arguments = Child("frontend", Path.Combine(app, "frontend-contract", "endpoints.schema.json")).Arguments },
                application = new { identifier = "com.example.packagetest", name = "Package fixture", version = "2.3.4", executableName = "PackagedApp", windowsIcon = "application.ico" },
                deployment = new { resources = new[] { "support data/helper.bin" } }
            }));
            if (args.Contains("--publish"))
            {
                await PublishConsumerAsync(app, false, false);
                if (packageFeed is not null) AssertIsolatedPackages(app);
                await PublishConsumerAsync(app, false, true);
                if (packageFeed is not null) AssertIsolatedPackages(app);
                foreach (var mode in new[] { "managed", "framework-dependent" })
                {
                    Assert(File.Exists(Path.Combine(app, "artifacts", ToolchainCli.HostRid(), mode, "wwwroot", "index.html")));
                    Assert(File.ReadAllText(Path.Combine(app, "artifacts", ToolchainCli.HostRid(), mode, "resources", "support data", "helper.bin")) == "declared resource");
                    if (OperatingSystem.IsWindows()) AssertPublishedMetadata(Path.Combine(app, "artifacts", ToolchainCli.HostRid(), mode, "PackagedApp.exe"));
                }
                var plain = Path.Combine(app, "artifacts", "plain-publish");
                await ConsumerProcess.RunAsync(new() { FileName = "dotnet", Arguments = ["publish", "App.csproj", "--disable-build-servers", "--no-restore", "-c", "Release", "-r", ToolchainCli.HostRid(), "--self-contained", "false", "-o", plain] }, app, default);
                Assert(File.ReadAllText(Path.Combine(plain, "resources", "support data", "helper.bin")) == "declared resource");
                Assert(File.Exists(Path.Combine(plain, "wwwroot", "index.html")));
            }
            if (args.Contains("--aot-consumer"))
            {
                await PublishConsumerAsync(app, true, false);
                using var restored = JsonDocument.Parse(File.ReadAllText(Path.Combine(app, "obj", "project.assets.json")));
                AssertAotRestore(restored.RootElement);
                if (packageFeed is not null) AssertIsolatedPackages(app);
                Assert(File.Exists(Path.Combine(app, "artifacts", ToolchainCli.HostRid(), "aot", "wwwroot", "index.html")));
                Assert(File.ReadAllText(Path.Combine(app, "artifacts", ToolchainCli.HostRid(), "aot", "resources", "support data", "helper.bin")) == "declared resource");
                if (OperatingSystem.IsWindows()) AssertPublishedMetadata(Path.Combine(app, "artifacts", ToolchainCli.HostRid(), "aot", "PackagedApp.exe"));
            }
        });
    if (args.Contains("--metadata-fixture") || args.Contains("--native-packages") || args.Contains("--desktop-packages") || args.Contains("--linux-packages"))
      foreach (var desktop in args.Contains("--desktop-packages") && args.Contains("--metadata-fixture") ? new[] { false, true } : new[] { args.Contains("--desktop-packages") })
        await TestAsync(desktop ? "generated desktop IPC runs through all publish modes and native packages" : "SDK links application identity, icon and manifest before publishing", async () =>
        {
            var app = Path.Combine(directory, desktop ? "desktop package fixture" : "console package fixture");
            if (desktop)
            {
                Starter.Create(app, packageVersion, packageFeed is null ? RepositoryRoot() : null);
            }
            else
            {
                Directory.CreateDirectory(Path.Combine(app, "wwwroot"));
                File.WriteAllText(Path.Combine(app, "wwwroot", "index.html"), "synthetic package assets");
            }
            WriteNuGetConfiguration(app);
            WriteSyntheticIcon(Path.Combine(app, "application.ico"));
            Directory.CreateDirectory(Path.Combine(app, "support data"));
            File.WriteAllText(Path.Combine(app, "support data", "helper.bin"), "declared resource");
            var identity = "com.example.packagetest.run" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(Path.Combine(app, "support data", "Example.class"), [0xca, 0xfe, 0xba, 0xbe, 0, 0, 0, 61, 0, 1]);
            var linuxPackages = args.Contains("--linux-packages");
            string? macIcon = null;
            if (OperatingSystem.IsMacOS())
            {
                var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAAAmUlEQVR42u3QQRHAIADAMEAKWhCH6yEjjzUKep373G/82NIBWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDdABWgN0gNYAHaA1QAdoDw12Am0s2OO7AAAAAElFTkSuQmCC");
                var icon = new byte[png.Length + 16];
                "icns"u8.CopyTo(icon);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(icon.AsSpan(4), icon.Length);
                "icp6"u8.CopyTo(icon.AsSpan(8));
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(icon.AsSpan(12), png.Length + 8);
                png.CopyTo(icon, 16);
                Directory.CreateDirectory(Path.Combine(app, "mac-icons"));
                File.WriteAllBytes(Path.Combine(app, "mac-icons", "application.icns"), icon);
                macIcon = "mac-icons/application.icns";
            }
            if (linuxPackages)
            {
                if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("--linux-packages requires Linux.");
                var runtimeIndex = Array.IndexOf(args, "--appimage-runtime");
                if (runtimeIndex < 0 || runtimeIndex + 1 >= args.Length) throw new ArgumentException("--linux-packages requires --appimage-runtime <verified-local-runtime>.");
                File.Copy(Path.GetFullPath(args[runtimeIndex + 1]), Path.Combine(app, "appimage-runtime"));
                File.WriteAllText(Path.Combine(app, "application.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"256\" height=\"256\"><rect width=\"256\" height=\"256\" fill=\"#224488\"/></svg>");
            }
            File.WriteAllText(Path.Combine(app, "netwiv.conf.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                application = new { identifier = identity, name = "Package fixture", version = "2.3.4", executableName = "PackagedApp", windowsIcon = "application.ico", linuxIcon = linuxPackages ? "application.svg" : null, macOSIcon = macIcon,
                    integration = new { protocols = linuxPackages || OperatingSystem.IsMacOS() ? new[] { "netwiv-packagefixture" } : [],
                        fileAssociations = linuxPackages || OperatingSystem.IsMacOS() ? new[] { new { extension = ".nwfixture", mimeType = "application/x-netwiv-packagefixture", description = "Literal & package fixture" } } : [] } },
                deployment = new { resources = new[] { "support data/helper.bin", "support data/Example.class" }, windows = new { desktop = false, startMenu = false }, appImageRuntime = linuxPackages ? "appimage-runtime" : null }
            }));
            var sdk = Path.Combine(RepositoryRoot(), "src", "NetWiv.Desktop.Sdk");
            if (desktop)
            {
                PrepareDesktopPackageFixture(app, verifyBundleIdentity: OperatingSystem.IsMacOS());
                if (args.Contains("--linux-upgrade-recovery")) LinuxPackageLifecycleTests.Prepare(app);
            }
            else
            {
                File.WriteAllText(Path.Combine(app, "App.csproj"), packageFeed is not null
                    ? "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><PackageReference Include=\"NetWiv.Desktop.Sdk\" Version=\"" + packageVersion + "\" PrivateAssets=\"all\"/></ItemGroup></Project>"
                    : "<Project Sdk=\"Microsoft.NET.Sdk\"><Import Project=\"" +
                    System.Security.SecurityElement.Escape(Path.Combine(sdk, "buildTransitive", "NetWiv.Desktop.Sdk.props")) + "\"/><PropertyGroup><TargetFramework>net8.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings></PropertyGroup><ItemGroup><ProjectReference Include=\"" +
                    System.Security.SecurityElement.Escape(Path.Combine(sdk, "NetWiv.Desktop.Sdk.csproj")) + "\" ReferenceOutputAssembly=\"false\" GlobalPropertiesToRemove=\"RuntimeIdentifier;SelfContained;PublishAot\"/></ItemGroup><Import Project=\"" +
                    System.Security.SecurityElement.Escape(Path.Combine(sdk, "buildTransitive", "NetWiv.Desktop.Sdk.targets")) + "\"/></Project>");
                File.WriteAllText(Path.Combine(app, "Program.cs"), """
                    var root = AppContext.BaseDirectory;
                    var executable = new DirectoryInfo(root);
                    if (OperatingSystem.IsMacOS() && executable.Name == "MacOS" && executable.Parent?.Name == "Contents" && executable.Parent.Parent?.Extension == ".app")
                        root = Path.Combine(executable.Parent.FullName, "Resources");
                    return File.Exists(Path.Combine(root, "wwwroot", "index.html")) ? 0 : 7;
                    """);
            }
            foreach (var mode in new[] { "managed", "framework-dependent", "aot" })
            {
                await PublishConsumerAsync(app, mode == "aot", mode == "framework-dependent");
                if (packageFeed is not null) AssertIsolatedPackages(app);
                var publish = Path.Combine(app, "artifacts", ToolchainCli.HostRid(), mode);
                Assert(DeploymentPayload.Validate(publish, ToolchainCli.HostRid()).Backend == (desktop ? ToolchainCli.HostRid() switch { "win-x64" => "windows", "linux-x64" => "linux", _ => "macos" } : "none"));
                var executable = Path.Combine(publish, OperatingSystem.IsWindows() ? "PackagedApp.exe" : "PackagedApp");
                Assert(File.ReadAllText(Path.Combine(publish, "resources", "support data", "helper.bin")) == "declared resource");
                if (OperatingSystem.IsWindows()) AssertPublishedMetadata(executable);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await ProcessRunner.RunAsync(new() { FileName = executable }, publish, timeout.Token);
                Console.WriteLine("PASS: " + mode + (desktop ? " generated desktop frontend IPC" : " SDK metadata executable"));
            }
            if (args.Contains("--native-packages") || desktop || linuxPackages)
            {
                var packageModes = OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ? new[] { "managed", "aot" } : new[] { "aot" };
                foreach (var packageMode in packageModes)
                {
                    var payload = Path.Combine(app, "artifacts", ToolchainCli.HostRid(), packageMode);
                    var formats = OperatingSystem.IsWindows() ? "msi,nsis" : OperatingSystem.IsMacOS() ? "app,dmg" : linuxPackages ? "deb,rpm,appimage" : "deb";
                    var output = OperatingSystem.IsWindows() ? Path.Combine(app, "artifacts", "bundles") : Path.Combine(app, "artifacts", "bundles", packageMode);
                    var artifacts = await DesktopBundler.BundlePublishedAsync(app, ToolchainCli.HostRid(), payload, output, formats, true);
                    Assert(artifacts.All(path => Directory.Exists(path) || new FileInfo(path).Length > 0));
                    if (OperatingSystem.IsWindows()) await VerifyWindowsPackages(app, payload, artifacts, args.Contains("--msi-lifecycle"));
                    if (OperatingSystem.IsLinux())
                    {
                        await VerifyLinuxPackages(app, payload, artifacts, identity.ToLowerInvariant(), packageMode, linuxPackages);
                        Console.WriteLine("PASS: " + packageMode + " Linux package metadata, " + (desktop ? "native IPC" : "SDK executable") + " and owned install/removal");
                        if (desktop && args.Contains("--linux-upgrade-recovery")) await LinuxPackageLifecycleTests.RunAsync(app, payload, packageMode);
                    }
                    if (OperatingSystem.IsMacOS())
                    {
                        await VerifyMacPackages(app, artifacts, identity, desktop);
                        Console.WriteLine("PASS: " + packageMode + " macOS app and mounted DMG checks");
                    }
                }
            }
        });
    completed = true;
    Console.WriteLine($"PASS {count}: independent desktop toolchain");
    return 0;
}
finally
{
    // This test owns an absolute, randomly named child of the OS temporary directory.
    if (Path.GetDirectoryName(directory) != FixturePaths.TemporaryBase) throw new InvalidOperationException("Unexpected test directory.");
    try
    {
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(directory, recursive: true); break; }
            catch (IOException) when (attempt < 149) { await Task.Delay(100); }
            catch (UnauthorizedAccessException) when (attempt < 149) { await Task.Delay(100); }
        }
    }
    catch (Exception exception) when (!completed && exception is IOException or UnauthorizedAccessException)
    { Console.Error.WriteLine("Temporary fixture cleanup failed after the test failure: " + exception.Message); }
}

void WriteConfig(string text) => File.WriteAllText(Path.Combine(directory, "netwiv.conf.json"), text);
void WriteNuGetConfiguration(string app) => File.WriteAllText(Path.Combine(app, "NuGet.Config"), "<configuration><config><add key=\"globalPackagesFolder\" value=\"" +
    System.Security.SecurityElement.Escape(Path.Combine(directory, "packages")) + "\"/></config><fallbackPackageFolders><clear/></fallbackPackageFolders><packageSources><clear/>" +
    (packageFeed is null ? "" : "<add key=\"local\" value=\"" + System.Security.SecurityElement.Escape(packageFeed) + "\"/>") +
    "<add key=\"nuget\" value=\"https://api.nuget.org/v3/index.json\"/></packageSources>" +
    (packageFeed is null ? "" : "<packageSourceMapping><clear/><packageSource key=\"local\"><package pattern=\"NetWiv.*\"/></packageSource><packageSource key=\"nuget\"><package pattern=\"*\"/></packageSource></packageSourceMapping>") + "</configuration>");
string? Option(string name)
{
    var index = Array.IndexOf(args, name);
    if (index < 0) return null;
    if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException(name + " requires a value.");
    return args[index + 1];
}
static void AssertAotRestore(JsonElement assets)
{
    var rid = ToolchainCli.HostRid();
    var downloads = assets.GetProperty("project").GetProperty("frameworks").GetProperty("net10.0").GetProperty("downloadDependencies");
    var runtime = downloads.EnumerateArray().Single(item => item.GetProperty("name").GetString() == "Microsoft.NETCore.App.Runtime." + rid);
    var version = assets.GetProperty("libraries").EnumerateObject()
        .Single(package => package.Name.StartsWith("Microsoft.DotNet.ILCompiler/", StringComparison.Ordinal)).Name.Split('/')[1];
    Assert(version.StartsWith("10.0.", StringComparison.Ordinal));
    Assert(runtime.GetProperty("version").GetString() == $"[{version}, {version}]");
}
void AssertIsolatedPackages(string app)
{
    using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(app, "obj", "project.assets.json")));
    if (packageFeed is not null) Assert(!assets.RootElement.GetProperty("libraries").EnumerateObject().Any(library => library.Value.GetProperty("type").GetString() == "project"));
    var folders = assets.RootElement.GetProperty("packageFolders").EnumerateObject().Select(folder => Path.GetFullPath(folder.Name).TrimEnd(Path.DirectorySeparatorChar)).ToArray();
    var matches = folders.Count(folder => string.Equals(folder, Path.Combine(directory, "packages"), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    if (folders.Length != 1 || matches != 1)
    {
        var fallbackCount = assets.RootElement.GetProperty("project").GetProperty("restore").TryGetProperty("fallbackFolders", out var fallback) ? fallback.GetArrayLength() : 0;
        throw new InvalidOperationException($"Restore must use only the isolated package cache; found {folders.Length} package folders, {matches} isolated matches and {fallbackCount} fallback folders.");
    }
}
void Test(string name, Action action) { action(); count++; Console.WriteLine("PASS: " + name); }
async Task TestAsync(string name, Func<Task> action) { await action(); count++; Console.WriteLine("PASS: " + name); }
static async Task<(int ExitCode, string Output)> CaptureDotNetAsync(string directory, string[] arguments, CancellationToken cancellationToken = default)
{
    var info = ConsumerProcess.CreateStartInfo(new() { FileName = "dotnet", Arguments = arguments }, directory);
    info.RedirectStandardOutput = true; info.RedirectStandardError = true;
    using var process = Process.Start(info)!;
    using var registration = cancellationToken.Register(() => ProcessRunner.Stop(process));
    var stdout = process.StandardOutput.ReadToEndAsync();
    var stderr = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    cancellationToken.ThrowIfCancellationRequested();
    return (process.ExitCode, await stdout + await stderr);
}
static void Assert(bool condition) { if (!condition) throw new InvalidOperationException("Assertion failed."); }
static void Throws<T>(Action action) where T : Exception { try { action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T) { return; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
static ToolCommand Child(params string[] arguments) => new() { FileName = "dotnet", Arguments = [typeof(Program).Assembly.Location, "--child", ..arguments] };
static Task PublishConsumerAsync(string directory, bool aot, bool frameworkDependent)
{
    var arguments = new List<string> { "cli", "build", "--directory", directory, "--rid", ToolchainCli.HostRid() };
    if (aot) arguments.Add("--aot");
    if (frameworkDependent) arguments.Add("--framework-dependent");
    return ConsumerProcess.RunAsync(Child(arguments.ToArray()), directory, default);
}
static void AssertPublishedMetadata(string path)
{
    var version = FileVersionInfo.GetVersionInfo(path);
    Assert(version.FileVersion == "2.3.4.0" && version.ProductName == "Package fixture");
    using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(path));
    Assert(pe.PEHeaders.PEHeader!.ResourceTableDirectory.Size > 0);
    var resources = pe.GetSectionData(pe.PEHeaders.PEHeader.ResourceTableDirectory.RelativeVirtualAddress).GetContent().AsSpan();
    var count = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(resources[12..]) + System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(resources[14..]);
    var types = new HashSet<uint>();
    for (var index = 0; index < count; index++) types.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(resources[(16 + 8 * index)..]));
    Assert(types.IsSupersetOf(new uint[] { 3, 14, 16, 24 }));
}
static void WriteSyntheticIcon(string path)
{
    using var stream = File.Create(path); using var writer = new BinaryWriter(stream);
    writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)1);
    writer.Write((byte)16); writer.Write((byte)16); writer.Write((byte)0); writer.Write((byte)0); writer.Write((ushort)1); writer.Write((ushort)32); writer.Write(1128); writer.Write(22);
    writer.Write(40); writer.Write(16); writer.Write(32); writer.Write((ushort)1); writer.Write((ushort)32); writer.Write(0); writer.Write(1088); writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
    for (var pixel = 0; pixel < 256; pixel++) writer.Write(0xff884422u);
    writer.Write(new byte[64]);
}
static void PrepareDesktopPackageFixture(string application, string? host = null, string? assets = null, bool verifyBundleIdentity = false)
{
    var path = Path.Combine(host ?? application, "Program.cs");
    var profile = JsonSerializer.Serialize(Path.Combine(application, "webview-profile"));
    var context = OperatingSystem.IsMacOS() ? "Context = new BrowserContextOptions { Ephemeral = true }" : "ProfileDirectory = " + profile;
    var source = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal)
        .Replace("internal static class Program\n{", "internal static class Program\n{\n    internal static readonly TaskCompletionSource<string> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);", StringComparison.Ordinal)
        .Replace("builder.Permissions.AllowLocal(NetWiv.Desktop.Generated.DesktopEndpoints.Commands.greet);", "builder.Permissions.AllowLocal(NetWiv.Desktop.Generated.DesktopEndpoints.Commands.greet);\n        builder.Permissions.AllowLocal(\"package.ack\");", StringComparison.Ordinal)
        .Replace("ResourceHandler = assets.HandleAsync", "ResourceHandler = assets.HandleAsync, " + context, StringComparison.Ordinal);
    var creation = "new WebViewOptions { Source = developmentSource, LocalPath = \"index.html\", ResourceHandler = assets.HandleAsync, " + context + " });";
    if (!source.Contains(creation, StringComparison.Ordinal)) throw new InvalidOperationException("The generated starter changed; update its real desktop package fixture.");
    source = source.Replace(creation, creation + "\n            try\n            {\n                var receipt = await Completion.Task.WaitAsync(TimeSpan.FromSeconds(30));\n                if (receipt != \"Hello World\") throw new InvalidOperationException(\"Packaged frontend IPC failed.\");\n            }\n            finally { await session.StopAsync(); }", StringComparison.Ordinal);
    source += "\ninternal static class PackageProbe\n{\n    [DesktopEndpoint(\"package.ack\")]\n    public static string Acknowledge(string value) { Program.Completion.TrySetResult(value); return value; }\n}\n";
    // Only the .app launcher test needs the branded native library and probe argument.
    if (verifyBundleIdentity)
    {
        source = source.Replace("var builder = DesktopApplication.CreateBuilder(backend);", "PackageBundleProbe.Verify();\n        var builder = DesktopApplication.CreateBuilder(backend);", StringComparison.Ordinal)
            .Replace("finally { installedPlugins?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }", "finally { installedPlugins?.DisposeAsync().AsTask().GetAwaiter().GetResult(); }\n        PackageBundleProbe.Complete();", StringComparison.Ordinal);
        source += """

            internal static class PackageBundleProbe
            {
                private static string? completion;
                private static string? identity;
                internal static void Verify()
                {
                    var arguments = Environment.GetCommandLineArgs();
                    if (arguments.Length == 1) return;
                    if (arguments.Length != 4 || arguments[1] != "--netwiv-bundle-probe") throw new InvalidOperationException("Unexpected bundle probe arguments.");
                    var native = BundleIdentifier();
                    try { identity = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(native); }
                    finally { StringFree(native); }
                    if (identity != arguments[2]) throw new InvalidOperationException("The native main bundle identifier does not match the configured application identity.");
                    completion = arguments[3];
                }
                internal static void Complete() { if (completion is not null) File.WriteAllText(completion, identity); }
                [System.Runtime.InteropServices.DllImport("netwiv-apple", EntryPoint = "nw_apple_bundle_identifier")]
                private static extern nint BundleIdentifier();
                [System.Runtime.InteropServices.DllImport("netwiv-apple", EntryPoint = "nw_apple_string_free")]
                private static extern void StringFree(nint value);
            }
            """;
    }
    File.WriteAllText(path, source);
    File.WriteAllText(Path.Combine(assets ?? Path.Combine(application, "wwwroot"), "app.js"), """
        import { connectDesktopClient, defineEndpoint } from './netwiv-desktop.js';
        const client = await connectDesktopClient({ timeoutMs: 10000 });
        try {
          const result = await client.invoke(defineEndpoint('greet'), 'World');
          await client.invoke(defineEndpoint('package.ack'), result);
        } catch (error) {
          await client.invoke(defineEndpoint('package.ack'), 'failure:' + error.message);
        } finally { client.dispose(); }
        """);
}
static async Task VerifyWindowsPackages(string application, string payload, string[] artifacts, bool msiLifecycle)
{
    var extraction = Path.Combine(application, "msi-extraction");
    var msi = artifacts.Single(path => path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));
    var wxs = Path.Combine(application, "extracted.wxs");
    await ProcessRunner.RunAsync(new() { FileName = "dark.exe", Arguments = ["-nologo", "-x", extraction, msi, wxs] }, application, default);
    var tree = System.Xml.Linq.XDocument.Load(wxs);
    var layout = Path.Combine(application, "msi-layout"); Directory.CreateDirectory(layout);
    Restore(tree.Descendants().Single(element => element.Name.LocalName == "Directory" && element.Attribute("Id")?.Value == "INSTALLDIR"), layout);
    var extracted = Path.Combine(layout, "PackagedApp.exe");
    Assert(File.ReadAllBytes(extracted).SequenceEqual(File.ReadAllBytes(Path.Combine(payload, "PackagedApp.exe"))));
    await RunApplication(extracted);
    Assert(!Directory.EnumerateFiles(layout, "NetWiv.Toolchain*", SearchOption.AllDirectories).Any());
    var installer = artifacts.Single(path => path.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase));
    var installed = Path.Combine(Path.GetDirectoryName(application)!, "nsis-install");
    if (installed.Any(char.IsWhiteSpace)) throw new InvalidOperationException("The isolated NSIS lifecycle fixture requires a temporary path without spaces for its final /D argument.");
    Directory.CreateDirectory(installed);
    File.WriteAllText(Path.Combine(installed, "unrelated-user-file.txt"), "preserve");
    try
    {
        await ProcessRunner.RunAsync(new() { FileName = installer, Arguments = ["/S", "/D=" + installed] }, application, default);
        Assert(File.Exists(Path.Combine(installed, "PackagedApp.exe")));
        await RunApplication(Path.Combine(installed, "PackagedApp.exe"));
    }
    finally
    {
        var uninstaller = Path.Combine(installed, "uninstall.exe");
        if (File.Exists(uninstaller)) await ProcessRunner.RunAsync(new() { FileName = uninstaller, Arguments = ["/S", "_?=" + installed] }, application, default);
    }
    Assert(!File.Exists(Path.Combine(installed, "PackagedApp.exe")));
    Assert(File.ReadAllText(Path.Combine(installed, "unrelated-user-file.txt")) == "preserve");
    if (msiLifecycle)
    {
        var target = Path.Combine(Path.GetDirectoryName(application)!, "msi-install"); Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "unrelated-user-file.txt"), "preserve");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await ProcessRunner.RunAsync(new() { FileName = "msiexec.exe", Arguments = ["/i", msi, "/qn", "INSTALLDIR=" + target] }, application, timeout.Token);
            await RunApplication(Path.Combine(target, "PackagedApp.exe"));
        }
        finally
        {
            if (File.Exists(Path.Combine(target, "PackagedApp.exe")))
            {
                using var removalTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                await ProcessRunner.RunAsync(new() { FileName = "msiexec.exe", Arguments = ["/x", msi, "/qn"] }, application, removalTimeout.Token);
            }
        }
        Assert(!File.Exists(Path.Combine(target, "PackagedApp.exe")) && File.ReadAllText(Path.Combine(target, "unrelated-user-file.txt")) == "preserve");
    }

    static async Task RunApplication(string executable)
    {
        Assert(File.ReadAllText(Path.Combine(Path.GetDirectoryName(executable)!, "resources", "support data", "helper.bin")) == "declared resource");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await ProcessRunner.RunAsync(new() { FileName = executable }, Path.GetDirectoryName(executable)!, timeout.Token);
    }

    static void Restore(System.Xml.Linq.XElement directory, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in directory.Elements().Where(element => element.Name.LocalName == "Component").SelectMany(component => component.Elements().Where(element => element.Name.LocalName == "File")))
            File.Copy(file.Attribute("Source")!.Value, DesktopConfiguration.ResolveChild(destination, file.Attribute("Name")!.Value));
        foreach (var child in directory.Elements().Where(element => element.Name.LocalName == "Directory"))
            Restore(child, DesktopConfiguration.ResolveChild(destination, child.Attribute("Name")!.Value));
    }
}
static async Task VerifyLinuxPackages(string application, string payload, string[] artifacts, string identity, string packageMode, bool allFormats)
{
    var expectedFormats = allFormats ? new[] { ".deb", ".rpm", ".appimage" } : new[] { ".deb" };
    Assert(artifacts.Length == expectedFormats.Length && artifacts.Select(path => Path.GetExtension(path).ToLowerInvariant()).ToHashSet(StringComparer.Ordinal).SetEquals(expectedFormats));
    var expectedPayload = AssetPipeline.Inspect(payload);
    var expectedBackend = DeploymentPayload.Validate(payload, "linux-x64").Backend;
    Assert(packageMode is "managed" or "aot");
    Assert(File.Exists(Path.Combine(payload, "PackagedApp.dll")) == (packageMode == "managed"));
    Assert(File.Exists(Path.Combine(payload, "libcoreclr.so")) == (packageMode == "managed"));
    foreach (var artifact in artifacts)
    {
        var format = Path.GetExtension(artifact).ToLowerInvariant();
        var root = Path.Combine(application, "isolated-" + packageMode + "-" + format[1..]); Directory.CreateDirectory(root);
        var executable = Path.Combine(root, "usr", "lib", identity, "PackagedApp");
        var extra = Path.Combine(root, "usr", "lib", identity, "unrelated-user-file.txt");
        if (format == ".deb")
        {
            await Run("dpkg-deb", ["--extract", artifact, root]);
            await VerifyPayload(root, artifact);
            Directory.Delete(root, recursive: true); Directory.CreateDirectory(root);
            try
            {
                await Run("dpkg", ["--root", root, "--force-not-root", "--force-depends", "--install", artifact]);
                var status = File.ReadAllLines(Path.Combine(root, "var", "lib", "dpkg", "status"));
                Assert(status.Contains("Package: " + identity) && status.Contains("Version: 2.3.4") && status.Contains("Status: install ok installed"));
                await VerifyPayload(root, artifact); File.WriteAllText(extra, "preserve");
            }
            finally { if (File.Exists(executable)) await Run("dpkg", ["--root", root, "--force-not-root", "--remove", identity]); }
        }
        else if (format == ".rpm")
        {
            await Run("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--initdb"]);
            try
            {
                await Run("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--nodeps", "--noscripts", "--notriggers", "--install", artifact]);
                await Run("rpm", ["--query", "--package", "--scripts", artifact]);
                await Run("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--query", identity + "-2.3.4-1.x86_64"]);
                await VerifyPayload(root, artifact); File.WriteAllText(extra, "preserve");
            }
            finally { if (File.Exists(executable)) await Run("rpm", ["--root", root, "--dbpath", "/var/lib/rpm", "--nodeps", "--noscripts", "--notriggers", "--erase", identity]); }
        }
        else if (format == ".appimage")
        {
            await Run(artifact, ["--appimage-extract"], root);
            await VerifyPayload(Path.Combine(root, "squashfs-root"), artifact);
            await Run(Path.Combine(root, "squashfs-root", "AppRun"), []);
            await Run("env", ["APPIMAGE_EXTRACT_AND_RUN=1", artifact]);
            Console.WriteLine("PASS: AppImage contents, extracted launcher and extract-and-run");
            continue;
        }
        else throw new InvalidOperationException("Unexpected Linux package format.");
        Assert(!File.Exists(executable) && File.ReadAllText(extra) == "preserve");
        foreach (var entry in expectedPayload.Assets)
            Assert(!File.Exists(Path.Combine(root, "usr", "lib", identity, entry.Key)));
        if (File.Exists(Path.Combine(root, "usr", "share", "mime", "globs2")))
        {
            await UpdateMimeCaches(root);
            Assert(!File.ReadAllText(Path.Combine(root, "usr", "share", "mime", "globs2")).Contains("application/x-netwiv-packagefixture", StringComparison.Ordinal));
            Assert(!File.ReadAllText(Path.Combine(root, "usr", "share", "applications", "mimeinfo.cache")).Contains(identity, StringComparison.Ordinal));
        }
        Console.WriteLine("PASS: isolated " + format[1..] + " package install, executable and removal");
    }

    async Task VerifyPayload(string root, string artifact)
    {
        await LinuxPackageMetadataTests.VerifyAsync(artifact, root, application);
        var packaged = Path.Combine(root, "usr", "lib", identity);
        Assert(AssetPipeline.Inspect(packaged).Assets.SequenceEqual(expectedPayload.Assets));
        Assert(DeploymentPayload.Validate(packaged, "linux-x64").Backend == expectedBackend);
        var executable = Path.Combine(packaged, "PackagedApp");
        Assert(File.ReadAllBytes(executable).SequenceEqual(File.ReadAllBytes(Path.Combine(payload, "PackagedApp"))));
        Assert(File.ReadAllText(Path.Combine(root, "usr", "lib", identity, "resources", "support data", "helper.bin")) == "declared resource");
        Assert(File.Exists(Path.Combine(root, "usr", "lib", identity, "wwwroot", "index.html")));
        Assert(File.ReadAllText(Path.Combine(root, "usr", "share", "applications", identity + ".desktop")).Contains("Exec=" + identity, StringComparison.Ordinal));
        Assert(!Directory.EnumerateFiles(root, "NetWiv.Toolchain*", SearchOption.AllDirectories).Any());
        var mime = Path.Combine(root, "usr", "share", "mime", "packages", identity + ".xml");
        if (File.Exists(mime))
        {
            var xml = System.Xml.Linq.XDocument.Load(mime);
            Assert(xml.Descendants().Single(element => element.Name.LocalName == "glob").Attribute("pattern")!.Value == "*.nwfixture");
            await UpdateMimeCaches(root);
            Assert(File.ReadAllText(Path.Combine(root, "usr", "share", "mime", "globs2")).Contains(":application/x-netwiv-packagefixture:*.nwfixture", StringComparison.Ordinal));
            Assert(File.ReadAllText(Path.Combine(root, "usr", "share", "applications", "mimeinfo.cache")).Contains("application/x-netwiv-packagefixture=" + identity + ".desktop;", StringComparison.Ordinal));
        }
        await Run(executable, []);
    }
    async Task UpdateMimeCaches(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "usr", "share", "mime", "packages"));
        Directory.CreateDirectory(Path.Combine(root, "usr", "share", "applications"));
        await Run("update-mime-database", [Path.Combine(root, "usr", "share", "mime")]);
        await Run("update-desktop-database", [Path.Combine(root, "usr", "share", "applications")]);
    }
    async Task Run(string file, string[] arguments, string? workingDirectory = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await ProcessRunner.RunAsync(new() { FileName = file, Arguments = arguments }, workingDirectory ?? application, timeout.Token);
    }
}
static async Task VerifyMacPackages(string application, string[] artifacts, string identity, bool desktop)
{
    Assert(artifacts.Length == 2 && artifacts.Count(path => path.EndsWith(".app", StringComparison.Ordinal)) == 1
        && artifacts.Count(path => path.EndsWith(".dmg", StringComparison.Ordinal)) == 1);
    await VerifyApp(artifacts.Single(path => path.EndsWith(".app", StringComparison.Ordinal)));
    var image = artifacts.Single(path => path.EndsWith(".dmg", StringComparison.Ordinal));
    // Keep the original inode locked until verification and replacement have both completed.
    using (var locked = File.Open(image, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        await DesktopBundler.VerifyDmgAsync("/usr/bin/hdiutil", image, Path.GetDirectoryName(image)!, default);
        using var verified = File.OpenRead(image);
        Assert(System.Security.Cryptography.SHA256.HashData(locked).SequenceEqual(System.Security.Cryptography.SHA256.HashData(verified)));
    }
    var mount = Path.Combine(application, "isolated-dmg-mount"); Directory.CreateDirectory(mount);
    await Run("hdiutil", ["attach", "-readonly", "-nobrowse", "-mountpoint", mount, image]);
    try
    {
        await VerifyApp(Directory.EnumerateDirectories(mount, "*.app").Single());
    }
    finally
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await DmgMountTests.DetachAsync(image, timeout.Token);
    }
    Console.WriteLine("PASS: signed app contents, read-only DMG mount and packaged executable");

    async Task VerifyApp(string app)
    {
        var contents = Path.Combine(app, "Contents");
        var dict = System.Xml.Linq.XDocument.Load(Path.Combine(contents, "Info.plist")).Root!.Element("dict")!;
        Assert(Value("CFBundleIdentifier") == identity && Value("CFBundleShortVersionString") == "2.3.4");
        Assert(Value("CFBundleExecutable") == "PackagedApp" && Value("CFBundleName") == "Package fixture" && Value("CFBundleVersion") == "2.3.4");
        Assert(Value("CFBundleIconFile") == "application.icns");
        Assert(File.ReadAllBytes(Path.Combine(contents, "Resources", "application.icns")).SequenceEqual(File.ReadAllBytes(Path.Combine(application, "mac-icons", "application.icns"))));
        var urlType = Element("CFBundleURLTypes").Elements("dict").Single();
        Assert(DictionaryValue(urlType, "CFBundleURLName").Value == identity && DictionaryValue(urlType, "CFBundleTypeRole").Value == "Editor");
        Assert(DictionaryValue(urlType, "CFBundleURLSchemes").Elements("string").Select(value => value.Value).SequenceEqual(["netwiv-packagefixture"]));
        var documentType = Element("CFBundleDocumentTypes").Elements("dict").Single();
        Assert(DictionaryValue(documentType, "CFBundleTypeName").Value == "Literal & package fixture");
        Assert(DictionaryValue(documentType, "CFBundleTypeRole").Value == "Editor" && DictionaryValue(documentType, "LSHandlerRank").Value == "Alternate");
        Assert(DictionaryValue(documentType, "CFBundleTypeExtensions").Elements("string").Select(value => value.Value).SequenceEqual(["nwfixture"]));
        Assert(DictionaryValue(documentType, "CFBundleTypeMIMETypes").Elements("string").Select(value => value.Value).SequenceEqual(["application/x-netwiv-packagefixture"]));
        Assert(File.Exists(Path.Combine(contents, "Resources", "wwwroot", "index.html")));
        Assert(File.ReadAllText(Path.Combine(contents, "Resources", "resources", "support data", "helper.bin")) == "declared resource");
        Assert(File.ReadAllBytes(Path.Combine(contents, "Resources", "resources", "support data", "Example.class")).SequenceEqual(File.ReadAllBytes(Path.Combine(application, "support data", "Example.class"))));
        Assert(!Directory.EnumerateFiles(app, "NetWiv.Toolchain*", SearchOption.AllDirectories).Any());
        Assert(!Directory.EnumerateDirectories(app, "*", SearchOption.AllDirectories).Any(path => path.EndsWith(".dSYM", StringComparison.OrdinalIgnoreCase)));
        var executable = Path.Combine(contents, "MacOS", "PackagedApp");
        var header = new byte[4];
        using (var stream = File.OpenRead(executable)) Assert(stream.Read(header) == 4 && BitConverter.ToUInt32(header) == 0xfeedfacf);
        Assert(File.ResolveLinkTarget(Path.Combine(contents, "Resources", "PackagedApp"), returnFinalTarget: true)?.FullName == executable);
        Assert(File.Exists(Path.Combine(contents, "Resources", DeploymentPayload.ManifestFileName)));
        Assert(!Directory.Exists(Path.Combine(contents, "MacOS", "wwwroot")) && !Directory.Exists(Path.Combine(contents, "MacOS", "resources")));
        await Run("codesign", ["--verify", "--deep", "--strict", app]);
        if (desktop)
        {
            var completion = Path.Combine(application, "bundle-completion-" + Guid.NewGuid().ToString("N"));
            await Run(executable, ["--netwiv-bundle-probe", identity, completion]);
            Assert(File.ReadAllText(completion) == identity); File.Delete(completion);
            await Run("open", ["-n", "-W", app, "--args", "--netwiv-bundle-probe", identity, completion]);
            Assert(File.ReadAllText(completion) == identity); File.Delete(completion);
        }
        else await Run(executable, []);
        string? Value(string key) => dict.Elements("key").Single(element => element.Value == key).NextNode is System.Xml.Linq.XElement value ? value.Value : null;
        System.Xml.Linq.XElement Element(string key) => DictionaryValue(dict, key);
        static System.Xml.Linq.XElement DictionaryValue(System.Xml.Linq.XElement dictionary, string key) =>
            dictionary.Elements("key").Single(element => element.Value == key).NextNode as System.Xml.Linq.XElement
                ?? throw new InvalidOperationException("Missing configured Apple bundle metadata: " + key);
    }
    async Task Run(string file, string[] arguments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await ProcessRunner.RunAsync(new() { FileName = file, Arguments = arguments }, application, timeout.Token);
    }
}
static async Task VerifyDotNet10ToolAsync(string executable, string tools, string application)
{
    if (Environment.Version.Major != 10) throw new InvalidOperationException("Run --dotnet10-only with -p:NetWivTestFramework=net10.0.");
    var runtimeConfig = Directory.EnumerateFiles(tools, "NetWiv.Toolchain.runtimeconfig.json", SearchOption.AllDirectories).Single();
    using (var config = JsonDocument.Parse(File.ReadAllText(runtimeConfig)))
        Assert(config.RootElement.GetProperty("runtimeOptions").GetProperty("rollForward").GetString() == "Major");
    var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar);
    var version = Path.GetFileName(runtime);
    var source = Path.GetFullPath(Path.Combine(runtime, "..", "..", ".."));
    var isolated = Path.Combine(application, "dotnet10-only"); Directory.CreateDirectory(isolated);
    Copy(runtime, Path.Combine(isolated, "shared", "Microsoft.NETCore.App", version));
    Copy(Path.Combine(source, "host", "fxr", version), Path.Combine(isolated, "host", "fxr", version));
    var host = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    File.Copy(Path.Combine(source, host), Path.Combine(isolated, host));
    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(isolated, host), File.GetUnixFileMode(Path.Combine(source, host)));
    Assert(Directory.EnumerateDirectories(Path.Combine(isolated, "shared", "Microsoft.NETCore.App")).Single() == Path.Combine(isolated, "shared", "Microsoft.NETCore.App", version));
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = application };
    start.ArgumentList.Add("--help");
    start.Environment["DOTNET_ROOT"] = isolated;
    start.Environment[System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "DOTNET_ROOT_ARM64" : "DOTNET_ROOT_X64"] = isolated;
    start.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
    start.Environment.Remove("DOTNET_ROLL_FORWARD");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the isolated .NET10 tool.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try { await process.WaitForExitAsync(timeout.Token); }
    catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
    Assert(process.ExitCode == 0);
    Console.WriteLine("PASS: installed canonical tool runs with only the .NET10 runtime");

    static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file)); Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, File.GetUnixFileMode(file));
        }
    }
}
static string RepositoryRoot()
{
    var current = new DirectoryInfo(AppContext.BaseDirectory);
    while (current is not null && !File.Exists(Path.Combine(current.FullName, "NetWiv.sln"))) current = current.Parent;
    return current?.FullName ?? throw new InvalidOperationException("Run source consumer integration from a repository build.");
}
