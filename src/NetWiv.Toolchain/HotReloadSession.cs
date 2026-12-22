using System.Diagnostics;

namespace NetWiv.Toolchain;

internal sealed class HotReloadSession : IDisposable
{
    private readonly DesktopConfiguration config;
    private readonly string project, assets;
    private readonly HashSet<string> restartInputs, scopeFiles;
    private readonly DirectoryInfo signals;
    private readonly FileSystemWatcher watcher;
    private readonly long launch;
    private long managedEdit, assetEdit;
    private bool frontendFailed;
    private string? startup, delta, pendingAssets;

    internal HotReloadSession(DesktopConfiguration config, long launch, Action notify)
    {
        this.config = config;
        this.launch = launch;
        var root = config.ApplicationDirectory;
        project = DesktopConfiguration.ResolveChild(root, config.Project);
        assets = DesktopConfiguration.ResolveChild(root, config.AssetsDirectory);
        restartInputs = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            config.ConfigurationPath, Path.Combine(root, "netwiv.conf.json")
        };
        foreach (var input in config.Deployment.Resources.Concat([config.Application.LinuxIcon, config.Application.WindowsIcon, config.Application.MacOSIcon]))
            if (input is not null) restartInputs.Add(DesktopConfiguration.ResolveChild(root, input));

        scopeFiles = FindScopeFiles();
        signals = Directory.CreateTempSubdirectory("netwiv-dev-");
        File.WriteAllText(Signal("assets"), "");
        watcher = new FileSystemWatcher(signals.FullName);
        watcher.Created += (_, _) => notify();
        watcher.Changed += (_, _) => notify();
        watcher.Renamed += (_, _) => notify();
        watcher.Error += (_, _) => notify();
        watcher.EnableRaisingEvents = true;
    }

    private static bool Scoped(string path) => path.EndsWith(".razor.css", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".cshtml.css", StringComparison.OrdinalIgnoreCase);

    private HashSet<string> FindScopeFiles()
    {
        var files = new HashSet<string>(restartInputs.Comparer);
        if (config.DevServer is not null) return files;
        var directories = new Stack<string>();
        directories.Push(config.ApplicationDirectory);
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        while (directories.TryPop(out var directory))
        {
            try
            {
                foreach (var child in Directory.EnumerateDirectories(directory, "*", options))
                    if (!DevelopmentLoop.IgnoreDirectory(Path.GetFileName(child)) && !DevelopmentLoop.Within(assets, child))
                        directories.Push(child);
                foreach (var file in Directory.EnumerateFiles(directory, "*.css", options))
                    if (Scoped(file)) files.Add(file);
            }
            catch (DirectoryNotFoundException) { } // A directory was renamed during enumeration.
        }
        return files;
    }

    internal bool ScopesChanged() => !scopeFiles.SetEquals(FindScopeFiles()) &&
        Restart("scoped CSS files added or removed. Rebuilding Razor scope attributes");

    private string Signal(string name) => Path.Combine(signals.FullName, name);
    private string AssetsProperty => "NetWivAssetsDirectory=" + ToolchainCli.EscapeMsBuild(assets);
    private string[] Metadata => ToolchainCli.MetadataArguments(config.ApplicationDirectory, config);

    internal Process Start()
    {
        var environment = new Dictionary<string, string>
        {
            ["NETWIV_DESKTOP_WATCH"] = "1",
            ["NETWIV_HOT_RELOAD_STARTED_SIGNAL"] = Signal("started"),
            ["NETWIV_HOT_RELOAD_APPLIED_SIGNAL"] = Signal("applied"),
            ["NETWIV_HOT_RELOAD_CONTRACT_SIGNAL"] = Signal("contract")
        };
        if (config.DevServer is null)
        {
            environment["NETWIV_DEV_ASSETS"] = assets;
            environment["NETWIV_DEV_ASSET_SIGNAL"] = Signal("assets");
        }
        // Keep the SDK's browser refresh enabled. It owns static assets served by the app's own
        // web server, and dotnet watch 10 fails on such an edit when refresh is suppressed.
        return ProcessRunner.Start(new()
        {
            FileName = "dotnet",
            Arguments = ["watch", "--non-interactive", "--project", project, "run", "--no-launch-profile",
                "-c", "Debug", "-r", ToolchainCli.HostRid(), "--property:PublishAot=false",
                "--property:" + AssetsProperty, "--property:NetWivSkipLocalAssets=" + (config.DevServer is null ? "false" : "true"),
                ..Metadata.Select(argument => "--property:" + argument[3..])]
        }, config.ApplicationDirectory, config.DevServer?.ReadyUrl, environment);
    }

    internal async Task<bool> UpdateAsync(Dictionary<string, long> paths, CancellationToken token)
    {
        var now = paths.Count == 0 ? Stopwatch.GetTimestamp() : paths.Values.Min();
        var refresh = false;
        var scoped = false;
        var cssOnly = true;
        var frontend = false;
        var buildFrontend = false;
        foreach (var (path, changedAt) in paths)
        {
            if (path.Length == 0) return Restart("file watcher overflow");
            var name = Path.GetFileName(path);
            var suffix = Path.GetExtension(path).ToLowerInvariant();
            // FSEvents can replay creation events for files we already read at startup.
            // Compare with the exact input that was parsed, including edits during MSBuild evaluation.
            if (restartInputs.Comparer.Equals(path, config.ConfigurationPath))
            {
                try { if (File.ReadAllText(path) == config.ConfigurationText) continue; }
                catch (IOException) { } // Re-evaluate a missing or locked configuration in the outer loop.
            }
            if (config.DevServer is null && DevelopmentLoop.Within(assets, path) && !restartInputs.Contains(path))
            {
                refresh = true;
                cssOnly &= suffix == ".css";
                continue;
            }
            if (restartInputs.Contains(path) || suffix is ".csproj" or ".props" or ".targets" or ".resx" ||
                name is "global.json" or "NuGet.Config" or "packages.lock.json" || name.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase))
                return Restart("configuration or build input changed: " + name);

            if (suffix is ".cs" or ".razor" or ".cshtml")
            {
                managedEdit = changedAt;
                Console.WriteLine($"[dev] {name} changed. Applying .NET edits.");
            }
            else if (config.DevServer is null && Scoped(name))
            {
                if (File.Exists(path) != scopeFiles.Contains(path))
                    return Restart("scoped CSS files added or removed. Rebuilding Razor scope attributes");
                scoped = refresh = true;
            }
            else if (config.DevServer is not null) frontend = true;
            else if (config.BeforeBuild is not null && !Directory.Exists(path))
                buildFrontend = true;
        }

        if (File.Exists(Signal("contract"))) return Restart("IPC contract changed. Regenerating frontend types and registering endpoints");
        if (Read("started") is { } instance && startup != instance)
        {
            if (startup is not null && config.BeforeBuild is not null && config.FrontendContractDirectory is not null &&
                startup.Split(':').Last() != instance.Split(':').Last())
            {
                // An incompatible CLR edit can restart the app inside dotnet watch. The SDK
                // already exported the new contract, but the frontend still needs rebuilding.
                Console.WriteLine("[dev] IPC contract changed during .NET restart.");
                buildFrontend = true;
            }
            Report(startup is null ? "Managed host started" : "dotnet watch restarted the host after a non-live edit",
                startup is null ? launch : managedEdit);
            startup = instance;
            managedEdit = 0;
        }
        if (Read("applied") is { } applied && delta != applied)
        {
            Report(".NET Hot Reload applied", managedEdit);
            delta = applied;
            managedEdit = 0;
        }
        if (pendingAssets is not null && Read("assets.applied") is { } response && response.EndsWith(":" + pendingAssets, StringComparison.Ordinal))
        {
            Report(response.Split(':')[0] switch
            {
                "css" => "Stylesheet update dispatched",
                "noop" => "Assets unchanged",
                _ => "WebView reload dispatched"
            }, assetEdit);
            pendingAssets = null;
        }
        if (frontend) Console.WriteLine("[dev] Frontend change delegated to the development server.");
        if (buildFrontend && config.BeforeBuild is not null)
        {
            if (pendingAssets is not null)
            {
                // Invalidate an unread request before the build mutates the output tree.
                WriteAssetSignal("");
                pendingAssets = null;
            }
            try
            {
                await ProcessRunner.RunAsync(config.BeforeBuild, config.ApplicationDirectory, token).ConfigureAwait(false);
                frontendFailed = false;
                Report("Frontend rebuilt", now);
                refresh = config.DevServer is null;
                cssOnly = false;
            }
            catch (InvalidOperationException)
            {
                frontendFailed = true;
                Console.Error.WriteLine("[dev] Frontend build failed. Save a correction to retry.");
                return false;
            }
        }
        if (!refresh || frontendFailed) return false;
        if (scoped)
        {
            try
            {
                await ProcessRunner.RunAsync(new()
                {
                    FileName = "dotnet",
                    Arguments = ["msbuild", project, "-nologo", "-verbosity:quiet", "-t:NetWivRefreshScopedCss",
                        "-p:Configuration=Debug", "-p:RuntimeIdentifier=" + ToolchainCli.HostRid(), "-p:" + AssetsProperty, ..Metadata]
                }, config.ApplicationDirectory, token).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                Console.Error.WriteLine("[dev] Scoped CSS compilation failed. Save a correction to retry.");
                return false;
            }
        }
        assetEdit = now;
        pendingAssets = Guid.NewGuid().ToString("N");
        WriteAssetSignal((cssOnly ? "css:" : "reload:") + pendingAssets);
        return false;
    }

    private void WriteAssetSignal(string value)
    {
        File.WriteAllText(Signal("next"), value);
        File.Move(Signal("next"), Signal("assets"), true);
    }

    private string? Read(string name)
    {
        try
        {
            var path = Signal(name);
            if (!File.Exists(path)) return null;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(input);
            return reader.ReadToEnd();
        }
        catch (IOException) { return null; }
    }

    private static void Report(string message, long start) =>
        Console.WriteLine(start == 0 ? $"[dev] {message}." : $"[dev] {message} in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms.");

    private static bool Restart(string reason)
    {
        Console.WriteLine($"[dev] Restarting: {reason}.");
        return true;
    }

    public void Dispose()
    {
        watcher.Dispose();
        try { signals.Delete(recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("[dev] Could not remove the temporary Hot Reload signals."); }
    }
}
