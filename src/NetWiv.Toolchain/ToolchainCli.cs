using System.Runtime.InteropServices;

namespace NetWiv.Toolchain;

public static class ToolchainCli
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
            {
                Console.WriteLine($"netwiv init <directory> [--blazor | --integrate --assets <directory>] [--framework net8.0|net9.0|net10.0] (default {Starter.DefaultFramework}) [--yes] [--version <package-version>] [--source <NuGet-feed>] [--framework-source <directory>]\n" +
                    "netwiv audit --published <directory> --contract <ipc.contract.json> [--strict] [--details]\n" +
                    "netwiv build [--directory <app>] [--config <file>] [--rid win-x64|linux-x64|linux-arm64|osx-arm64] [--aot | --framework-dependent] [--output <directory>]\n" +
                    "netwiv bundle [--directory <app>] [--config <file>] [--formats <comma-separated-formats>] [--aot | --framework-dependent] [--publish-directory <directory>] [--output <directory>] [--no-sign]\n" +
                    "netwiv plugin init <directory> [--name <identifier>] [--id <reverse-DNS>] [--version <package-version>] [--framework-source <directory>]\n" +
                    "netwiv plugin install <name> --entry <RegistrationType> [--directory <app>] [--package <id> [--version <version>] | --project <csproj>]\n" +
                    "netwiv plugin remove <name> [--directory <app>]\n" +
                    "netwiv permissions author --endpoint <id> --effect allow|deny [--origin local|origin] [--output <file>]\n" +
                    "netwiv permissions inspect|compile <policy.json> [--contract <endpoints.schema.json>] [--output <file>]\n" +
                    "netwiv permissions check <policy.json> --endpoint <id> --origin <origin> --local-origin <origin> [--contract <schema>]\n" +
                    "netwiv info [--directory <app>]\nnetwiv completions --shell bash|zsh|fish|powershell|elvish [--output <file>]\n" +
                    "netwiv mcp [--directory <app>]\n" +
                    "netwiv update-feed <installer> --app <id> --rid <rid> --version <version> --url <https-url> --key <private.pem> --output <feed.json>\n" +
                    "netwiv icon <source.png> [--output <directory>]\n" +
                    "netwiv dev [--directory <app>] [--config <file>] [--aot] [--no-watch | --hot-reload | --no-hot-reload]");
                return 0;
            }
            if (args is ["--version"]) { Console.WriteLine(CurrentPackageVersion); return 0; }
            var options = Parse(args[1..]);
            if (args[0] == "audit")
            {
                RequireOptions(options, "published", "contract", "strict", "details");
                if (options.Positionals.Count != 0 || options.Value("published") is not { } published || options.Value("contract") is not { } contract)
                    throw new ArgumentException("audit requires --published and --contract.");
                try
                {
                    var audit = new IpcAudit(contract, options.Has("details"), Environment.GetEnvironmentVariable("NETWIV_IPC_SEED_FILE"));
                    audit.DirectoryTree(published);
                    audit.Report();
                    return options.Has("strict") && audit.Failed ? 1 : 0;
                }
                catch (Exception e) when (e is FormatException or KeyNotFoundException or IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
                { throw new InvalidDataException("Cannot inspect audit inputs."); }
            }
            if (args[0] == "update-feed")
            {
                RequireOptions(options, "app", "rid", "version", "url", "key", "output");
                string Required(string name) => options.Value(name) ?? throw new ArgumentException($"Missing --{name}.");
                if (options.Positionals is not [var installer]) throw new ArgumentException("Supply one installer.");
                if (!Version.TryParse(Required("version"), out var version) ||
                    !Uri.TryCreate(Required("url"), UriKind.Absolute, out var url) ||
                    !Path.GetExtension(installer).Equals(Path.GetExtension(url.AbsolutePath), StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Expected a numeric version and a URL matching the installer format.");
                using var input = File.OpenRead(installer);
                var hash = await System.Security.Cryptography.SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false);
                var release = new Desktop.UpdateRelease(Required("app"), Required("rid"), version, url, input.Length, Convert.ToHexString(hash));
                using var key = System.Security.Cryptography.ECDsa.Create();
                key.ImportFromPem(File.ReadAllText(Required("key")));
                var feed = release.Sign(key);
                using var output = new FileStream(Required("output"), FileMode.CreateNew, FileAccess.Write);
                output.Write(feed);
                return 0;
            }
            if (args[0] == "mcp")
            {
                RequireOptions(options, "directory");
                if (options.Positionals.Count != 0) throw new ArgumentException("Use mcp [--directory <app>].");
                await ProjectTools.RunAsync(Path.GetFullPath(options.Value("directory") ?? Environment.CurrentDirectory),
                    cancellationToken).ConfigureAwait(false);
                return 0;
            }
            if (args[0] == "permissions")
            {
                if (options.Positionals.Count == 0) throw new ArgumentException("Use permissions author, inspect, compile or check.");
                var action = options.Positionals[0];
                RequireOptions(options, action switch
                {
                    "author" => ["endpoint", "effect", "origin", "output"],
                    "check" => ["endpoint", "origin", "local-origin", "contract", "output"],
                    _ => ["contract", "output"]
                });
                string Required(string key) => options.Value(key) ?? throw new ArgumentException("--" + key + " is required.");
                if (options.Positionals.Count != (action == "author" ? 1 : 2)) throw new ArgumentException("Supply one permission policy file for inspect, compile or check.");
                var policy = action == "author" ? null : File.ReadAllText(options.Positionals[1]);
                var contract = options.Value("contract") is { } catalog ? File.ReadAllText(catalog) : null;
                var output = action switch
                {
                    "author" => PermissionCommands.Author(Required("endpoint"), Required("effect"), options.Value("origin") ?? "local"),
                    "inspect" => PermissionCommands.Inspect(policy!, contract),
                    "compile" => PermissionCommands.Compile(policy!, contract),
                    "check" => PermissionCommands.Check(policy!, Required("endpoint"), Required("origin"), Required("local-origin"), contract),
                    _ => throw new ArgumentException("Use permissions author, inspect, compile or check.")
                };
                if (options.Value("output") is not { } destination) Console.Write(output);
                else
                {
                    var path = Path.GetFullPath(destination); Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    using var writer = new StreamWriter(stream); writer.Write(output);
                }
                return 0;
            }
            if (args[0] == "icon")
            {
                RequireOptions(options, "output");
                if (options.Positionals.Count != 1) throw new ArgumentException("icon requires one PNG source.");
                await IconBuilder.GenerateAsync(options.Positionals[0], options.Value("output") ?? "icons", cancellationToken).ConfigureAwait(false);
                Console.WriteLine("Generated desktop PNG, ICO and ICNS icons.");
                return 0;
            }
            if (args[0] == "completions")
            {
                RequireOptions(options, "shell", "output");
                if (options.Positionals.Count != 0) throw new ArgumentException("Unexpected completion arguments.");
                var text = DeveloperCommands.Completions(options.Value("shell") ?? throw new ArgumentException("--shell is required."));
                if (options.Value("output") is not { } file) Console.Write(text);
                else
                {
                    var path = Path.GetFullPath(file);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    using var writer = new StreamWriter(stream); writer.Write(text);
                }
                return 0;
            }
            if (args[0] == "plugin")
            {
                if (options.Positionals.Count != 2) throw new ArgumentException("Use plugin init <directory>, install <name> or remove <name>.");
                switch (options.Positionals[0])
                {
                    case "init":
                        RequireOptions(options, "name", "id", "version", "framework-source");
                        DeveloperCommands.CreatePlugin(options.Positionals[1], options.Value("name") ?? "Application", options.Value("id") ?? "com.example.plugin",
                            options.Value("version") ?? CurrentPackageVersion, options.Value("framework-source"));
                        Console.WriteLine("Created static desktop plugin and explicit local permission helper.");
                        break;
                    case "install":
                        RequireOptions(options, "directory", "entry", "package", "version", "project");
                        PluginCommands.Install(options.Value("directory") ?? Environment.CurrentDirectory, options.Positionals[1],
                            options.Value("entry") ?? throw new ArgumentException("--entry is required."), options.Value("package"), options.Value("version"), options.Value("project"));
                        Console.WriteLine("Registered the explicit desktop plugin. No guest permissions were granted.");
                        break;
                    case "remove":
                        RequireOptions(options, "directory");
                        PluginCommands.Remove(options.Value("directory") ?? Environment.CurrentDirectory, options.Positionals[1]);
                        Console.WriteLine("Removed the desktop plugin declaration.");
                        break;
                    default: throw new ArgumentException("Use plugin init, install or remove.");
                }
                return 0;
            }
            if (args[0] == "init")
            {
                RequireOptions(options, "version", "source", "framework-source", "integrate", "assets", "framework", "yes", "blazor");
                if (options.Positionals.Count != 1) throw new ArgumentException("init requires one destination directory.");
                if (options.Has("blazor") && options.Has("integrate")) throw new ArgumentException("--blazor requires a new project.");
                var framework = options.Value("framework");
                if (framework is null && !options.Has("yes") && !Console.IsInputRedirected && !Console.IsOutputRedirected)
                {
                    while (true)
                    {
                        Console.Write($"Target framework (net8.0, net9.0, net10.0) [{Starter.DefaultFramework}]: ");
                        framework = (await Task.Run(Console.ReadLine, cancellationToken).WaitAsync(cancellationToken))?.Trim()
                            ?? throw new InvalidOperationException("Input ended before framework selection.");
                        if (framework == "") { framework = null; break; }
                        if (framework is "net8.0" or "net9.0" or "net10.0") break;
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                framework ??= Starter.DefaultFramework;
                if (options.Has("integrate")) Starter.Integrate(options.Positionals[0], options.Value("assets") ?? "dist", options.Value("version") ?? CurrentPackageVersion, options.Value("framework-source"), options.Value("source"), framework);
                else
                {
                    if (options.Has("assets")) throw new ArgumentException("--assets requires --integrate.");
                    Starter.Create(options.Positionals[0], options.Value("version") ?? CurrentPackageVersion, options.Value("framework-source"), options.Value("source"), framework, options.Has("blazor"));
                }
                Console.WriteLine("Created independent NetWiv desktop application.");
                if (!options.Has("framework-source"))
                    Console.WriteLine("From the application root, run 'dotnet tool restore' then 'dotnet tool run netwiv -- dev'.");
                return 0;
            }
            RequireOptions(options, args[0] switch { "info" => ["directory", "config", "rid"], "dev" => ["directory", "config", "aot", "no-watch", "hot-reload", "no-hot-reload"], "bundle" => ["directory", "config", "rid", "aot", "framework-dependent", "output", "formats", "publish-directory", "no-sign"], _ => ["directory", "config", "rid", "aot", "framework-dependent", "output"] });
            if (options.Positionals.Count != 0) throw new ArgumentException("Unexpected positional arguments.");
            var directory = Path.GetFullPath(options.Value("directory") ?? Environment.CurrentDirectory);
            if (args[0] == "info") DeveloperCommands.Info(directory, await ProjectConfiguration.LoadAsync(directory, options.Value("rid") ?? HostRid(), options.Value("config"), cancellationToken).ConfigureAwait(false));
            else if (args[0] == "build") await BuildAsync(directory, options.Value("rid") ?? HostRid(),
                options.Has("aot"), options.Has("framework-dependent"), options.Value("output"), cancellationToken, options.Value("config")).ConfigureAwait(false);
            else if (args[0] == "dev") await DevelopmentLoop.RunAsync(directory, !options.Has("no-watch"), cancellationToken, options.Has("aot"), options.Value("config"), options.Has("hot-reload"), options.Has("no-hot-reload")).ConfigureAwait(false);
            else if (args[0] == "bundle")
            {
                var rid = options.Value("rid") ?? HostRid();
                if (options.Has("aot") && options.Has("framework-dependent")) throw new ArgumentException("--aot and --framework-dependent cannot be combined.");
                var configuration = await ProjectConfiguration.LoadAsync(directory, rid, options.Value("config"), cancellationToken).ConfigureAwait(false);
                DesktopBundler.ValidateFormats(configuration, rid, options.Value("formats"));
                var publish = options.Value("publish-directory") ?? PublishDirectory(directory, rid, options.Has("aot"), options.Has("framework-dependent"), configuration.Deployment.WhiteLabel);
                if (!options.Has("publish-directory")) await BuildAsync(directory, rid, options.Has("aot"), options.Has("framework-dependent"), publish, cancellationToken, configuration.ConfigurationPath).ConfigureAwait(false);
                await DesktopBundler.BundlePublishedAsync(directory, rid, publish, options.Value("output") ?? Path.Combine(directory, "artifacts", "bundles", rid),
                    options.Value("formats"), options.Has("no-sign"), cancellationToken, configuration.ConfigurationPath).ConfigureAwait(false);
            }
            else throw new ArgumentException($"Unknown command '{args[0]}'.");
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return 130; }
        catch (Exception exception) when (exception is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or NotSupportedException or
            System.Security.Cryptography.CryptographicException)
        {
            Console.Error.WriteLine($"NetWiv: {exception.Message}");
            return 1;
        }
    }

    public static async Task BuildAsync(string directory, string rid, bool aot, bool frameworkDependent,
        string? output, CancellationToken cancellationToken = default, string? configurationPath = null)
    {
        ValidateRid(rid);
        if (aot && frameworkDependent) throw new ArgumentException("--aot and --framework-dependent cannot be combined.");
        var config = await ProjectConfiguration.LoadAsync(directory, rid, configurationPath, cancellationToken).ConfigureAwait(false);
        var whiteLabel = config.Deployment.WhiteLabel;
        var opaque = config.Deployment.Ipc?.IdentifierMode == "opaque";
        if (opaque && frameworkDependent)
            throw new ArgumentException("Opaque IPC requires a trimmed self-contained application or --aot.");
        var destination = Path.GetFullPath(output ?? PublishDirectory(directory, rid, aot, frameworkDependent, whiteLabel));
        ValidateOutput(directory, config, destination);
        if (whiteLabel && Directory.Exists(destination)) DeploymentPayload.CheckNames(destination);
        await RunBeforeBuildAsync(directory, config, rid, "Release", cancellationToken).ConfigureAwait(false);
        AssetPipeline.Inspect(DesktopConfiguration.ResolveChild(directory, config.AssetsDirectory));
        var arguments = new List<string> { "publish", DesktopConfiguration.ResolveChild(directory, config.Project), "--disable-build-servers", "-c", "Release", "-r", rid,
            "--self-contained", frameworkDependent ? "false" : "true", "-p:PublishAot=" + aot.ToString().ToLowerInvariant(),
            "-p:NetWivAssetsDirectory=" + EscapeMsBuild(DesktopConfiguration.ResolveChild(directory, config.AssetsDirectory)), "-o", destination };
        arguments.AddRange(MetadataArguments(directory, config));
        if (opaque && !aot) arguments.Add("-p:PublishTrimmed=true");
        if (whiteLabel && !aot) arguments.Add("-p:PublishSingleFile=true");
        await ProcessRunner.RunAsync(new() { FileName = "dotnet", Arguments = arguments.ToArray() }, directory, cancellationToken).ConfigureAwait(false);
        if (opaque || config.Deployment.ProtectAssets)
        {
            var payload = DeploymentPayload.Validate(destination, rid, whiteLabel);
            if ((payload.IpcFingerprint is not null) != opaque ||
                payload.ProtectedAssets != config.Deployment.ProtectAssets)
                throw new InvalidDataException("Refresh the desktop SDK before publishing protected assets or opaque IPC.");
        }
        if (whiteLabel)
        {
            DeploymentPayload.Validate(destination, rid, whiteLabel: true);
            WhiteLabel.VerifyExecutable(Path.Combine(destination, config.Application.ExecutableName + (rid == "win-x64" ? ".exe" : "")));
        }
        Console.WriteLine("Published independent desktop application.");
    }

    internal static async Task RunBeforeBuildAsync(string directory, DesktopConfiguration config, string rid,
        string configuration, CancellationToken cancellationToken)
    {
        if (config.BeforeBuild is not null)
        {
            if (config.FrontendContractDirectory is not null)
                await ProcessRunner.RunAsync(new() { FileName = "dotnet", Arguments = ["build", DesktopConfiguration.ResolveChild(directory, config.Project), "--disable-build-servers", "-c", configuration, "-r", rid,
                    "-p:PublishAot=false", "-p:NetWivGenerateFrontendOnly=true", ..MetadataArguments(directory, config)] }, directory, cancellationToken).ConfigureAwait(false);
            await ProcessRunner.RunAsync(config.BeforeBuild, directory, cancellationToken).ConfigureAwait(false);
        }
    }

    public static string HostRid()
    {
        if (OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64) return "win-x64";
        if (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64) return "linux-x64";
        if (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.Arm64) return "linux-arm64";
        if (OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64) return "osx-arm64";
        throw new PlatformNotSupportedException("The desktop toolchain supports win-x64, linux-x64, linux-arm64 and osx-arm64.");
    }

    private static string PublishDirectory(string directory, string rid, bool aot, bool frameworkDependent, bool whiteLabel) =>
        Path.Combine(directory, "artifacts", rid, (aot ? "aot" : frameworkDependent ? "framework-dependent" : "managed") +
            (whiteLabel ? "-white-label" : ""));

    internal static string[] MetadataArguments(string directory, DesktopConfiguration config) =>
    [
        "-p:NetWivConfigPath=" + EscapeMsBuild(string.IsNullOrEmpty(config.ConfigurationPath) ? Path.Combine(Path.GetFullPath(directory), "netwiv.conf.json") : config.ConfigurationPath),
        "-p:NetWivApplicationRoot=" + EscapeMsBuild(Path.GetFullPath(directory)),
        "-p:NetWivApplicationAssemblyName=" + EscapeMsBuild(config.Application.ExecutableName)
    ];

    public static string CurrentPackageVersion
    {
        get
        {
            using var stream = typeof(ToolchainCli).Assembly.GetManifestResourceStream("netwiv-package-version.txt")
                ?? throw new InvalidOperationException("The toolchain package version is missing.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim();
        }
    }

    internal static string EscapeMsBuild(string value)
    {
        var result = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
        {
            if ("%$@();,'*?\"".Contains(character, StringComparison.Ordinal)) result.Append('%').Append(((int)character).ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
            else result.Append(character);
        }
        return result.ToString();
    }

    public static void ValidateRid(string rid)
    {
        if (rid is not ("win-x64" or "linux-x64" or "linux-arm64" or "osx-arm64"))
            throw new ArgumentException("Supported desktop RIDs are win-x64, linux-x64, linux-arm64 and osx-arm64.");
    }

    public static void ValidateOutput(string directory, DesktopConfiguration configuration, string destination)
    {
        var application = Path.GetFullPath(directory);
        var assets = DesktopConfiguration.ResolveChild(application, configuration.AssetsDirectory);
        var projectDirectory = Path.GetDirectoryName(DesktopConfiguration.ResolveChild(application, configuration.Project))!;
        var output = Path.GetFullPath(destination);
        if (Contains(output, application) || Contains(output, projectDirectory) || Contains(output, assets) || Contains(assets, output))
            throw new ArgumentException("The publish output cannot contain application sources or overlap source assets.");
        if (File.Exists(output)) throw new ArgumentException("The publish output must be a directory.");
        for (var current = new DirectoryInfo(output); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("The publish output cannot traverse symbolic links or reparse points.");

        static bool Contains(string parent, string child)
        {
            var relative = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }

    private static Options Parse(string[] args)
    {
        var result = new Options();
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal)) { result.Positionals.Add(argument); continue; }
            var key = argument[2..];
            string? value = null;
            if (key is not ("strict" or "details" or "aot" or "framework-dependent" or "no-watch" or "no-sign" or "integrate" or "yes" or "blazor" or "hot-reload" or "no-hot-reload"))
            {
                if (++index == args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"--{key} requires a value.");
                value = args[index];
            }
            if (!result.Values.TryAdd(key, value)) throw new ArgumentException($"--{key} was supplied more than once.");
        }
        return result;
    }

    private static void RequireOptions(Options options, params string[] allowed)
    {
        foreach (var key in options.Values.Keys)
            if (!allowed.Contains(key, StringComparer.Ordinal)) throw new ArgumentException($"Unknown option --{key}.");
    }

    private sealed class Options
    {
        public Dictionary<string, string?> Values { get; } = new(StringComparer.Ordinal);
        public List<string> Positionals { get; } = [];
        public string? Value(string key) => Values.GetValueOrDefault(key);
        public bool Has(string key) => Values.ContainsKey(key);
    }
}
