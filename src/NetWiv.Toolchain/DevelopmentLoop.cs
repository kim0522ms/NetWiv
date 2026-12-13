using System.Diagnostics;
using System.Threading.Channels;
using System.Security.Cryptography;
using System.Text;

namespace NetWiv.Toolchain;

internal static class DevelopmentLoop
{
    public static async Task RunAsync(string directory, bool watch, CancellationToken cancellationToken, bool aot = false,
        string? configurationPath = null, bool forceHotReload = false, bool noHotReload = false)
    {
        if (forceHotReload && (!watch || aot || noHotReload))
            throw new ArgumentException("--hot-reload requires managed dev with watching enabled and cannot be combined with --no-hot-reload.");
        var hotReload = watch && !aot && !noHotReload;
        if (watch) Console.WriteLine(hotReload ? "[dev] Managed Hot Reload enabled." : $"[dev] Rebuild and restart ({(aot ? "NativeAOT" : "--no-hot-reload")}).");
        var edits = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        string? generatedAssets = null;
        string? generatedContract = null;
        string? activeConfiguration = null;
        bool Ignored(string path)
        {
            if (Path.GetRelativePath(directory, path).Split(Path.DirectorySeparatorChar).Any(IgnoreDirectory)) return true;
            if (string.Equals(activeConfiguration, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
            var name = Path.GetFileName(path);
            if (hotReload && (name.EndsWith(".tsbuildinfo", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith('~') || Path.GetExtension(name) is ".tmp" or ".swp" or ".swx")) return true;
            return Within(generatedAssets, path) || (Within(generatedContract, path) &&
                (!hotReload || name is "endpoints.ts" or "endpoints.schema.json" || path == generatedContract));
        }
        using var watcher = new FileSystemWatcher(directory) { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName };
        void Notify(string path)
        {
            if (path.Length != 0 && Ignored(path)) return;
            if (hotReload) edits.TryAdd(path, Stopwatch.GetTimestamp());
            changes.Writer.TryWrite(true);
        }
        void Changed(object sender, FileSystemEventArgs args) => Notify(args.FullPath);
        void Renamed(object sender, RenamedEventArgs args)
        {
            Notify(args.OldFullPath);
            Notify(args.FullPath);
        }
        watcher.Changed += Changed; watcher.Created += Changed; watcher.Deleted += Changed; watcher.Renamed += Renamed;
        watcher.Error += (_, _) => Notify("");
        watcher.EnableRaisingEvents = watch;
        HotReloadSession? live = null;
        Process? application = null;
        Process? server = null;
        string? activeServerUrl = null;
        ToolCommand? activeServerCommand = null;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (application is not null) { ProcessRunner.Stop(application); await application.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); application.Dispose(); application = null; }
                live?.Dispose();
                live = null;
                edits.Clear();
                var started = Stopwatch.GetTimestamp();
                DesktopConfiguration config;
                try { config = await ProjectConfiguration.LoadAsync(directory, ToolchainCli.HostRid(), configurationPath, cancellationToken, "Debug").ConfigureAwait(false); }
                catch (Exception exception) when (watch && exception is InvalidOperationException or InvalidDataException or IOException or System.Text.Json.JsonException)
                {
                    Console.Error.WriteLine(exception.Message + " Waiting for a source change.");
                    await changes.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    await DebounceAsync(changes, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var requestedServerUrl = config.DevServer?.ReadyUrl;
                activeConfiguration = config.ConfigurationPath;
                // A frontend build can leave a partial output tree on failure. Publish it only
                // after the command succeeds, never in response to its individual writes.
                generatedAssets = config.BeforeBuild is not null || config.DevServer is not null ? DesktopConfiguration.ResolveChild(directory, config.AssetsDirectory) : null;
                generatedContract = config.FrontendContractDirectory is null ? null : DesktopConfiguration.ResolveChild(directory, config.FrontendContractDirectory);
                if (server is not null && (activeServerUrl != requestedServerUrl ||
                    activeServerCommand?.FileName != config.DevServer?.Command.FileName ||
                    !activeServerCommand!.Arguments.SequenceEqual(config.DevServer!.Command.Arguments)))
                {
                    ProcessRunner.Stop(server); await server.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); server.Dispose(); server = null;
                }
                if (config.DevServer is not null && server is null)
                {
                    server = ProcessRunner.Start(config.DevServer.Command, directory);
                    activeServerUrl = requestedServerUrl;
                    activeServerCommand = config.DevServer.Command;
                    await WaitForServerAsync(server, config.DevServer.ReadyUrl, cancellationToken).ConfigureAwait(false);
                }
                var project = DesktopConfiguration.ResolveChild(directory, config.Project);
                live = hotReload ? new HotReloadSession(config, started, () => changes.Writer.TryWrite(true)) : null;
                string? builtInputs = null;
                try
                {
                    if (watch && !hotReload) builtInputs = Snapshot(directory, Ignored);
                    await ToolchainCli.RunBeforeBuildAsync(directory, config, ToolchainCli.HostRid(), "Debug", cancellationToken).ConfigureAwait(false);
                    if (live is null)
                    {
                        var arguments = new List<string> { aot ? "publish" : "build", project, "--disable-build-servers", "-c", "Debug", "-r", ToolchainCli.HostRid(),
                            "-p:PublishAot=" + aot.ToString().ToLowerInvariant(), "-p:NetWivAssetsDirectory=" + ToolchainCli.EscapeMsBuild(DesktopConfiguration.ResolveChild(directory, config.AssetsDirectory)) };
                        if (aot) arguments.AddRange(["--self-contained", "true", "-o", Path.Combine(directory, "artifacts", ToolchainCli.HostRid(), "dev-aot")]);
                        if (config.DevServer is not null) arguments.Add("-p:NetWivSkipLocalAssets=true");
                        arguments.AddRange(ToolchainCli.MetadataArguments(directory, config));
                        await ProcessRunner.RunAsync(new() { FileName = "dotnet", Arguments = arguments.ToArray() }, directory, cancellationToken).ConfigureAwait(false);
                        if (watch)
                        {
                            if (changes.Reader.TryRead(out _)) await DebounceAsync(changes, cancellationToken).ConfigureAwait(false);
                            // Output-heavy publishing can overflow the native watcher buffer. A
                            // rescan distinguishes real input changes from output-only events.
                            if (builtInputs != Snapshot(directory, Ignored)) continue;
                        }
                    }
                }
                catch (Exception exception) when (watch && exception is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine(exception.Message + " Waiting for a source change.");
                    await changes.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    await DebounceAsync(changes, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                application = live is not null
                    ? live.Start()
                    : aot
                    ? ProcessRunner.Start(new() { FileName = Path.Combine(directory, "artifacts", ToolchainCli.HostRid(), "dev-aot", config.Application.ExecutableName + (OperatingSystem.IsWindows() ? ".exe" : "")) }, directory, requestedServerUrl)
                    : ProcessRunner.Start(new() { FileName = "dotnet", Arguments = ["run", "--project", project, "-c", "Debug", "-r", ToolchainCli.HostRid(), "--no-build", "--no-restore", ..ToolchainCli.MetadataArguments(directory, config)] }, directory, requestedServerUrl);
                if (live is null) Console.WriteLine($"[dev] Application launched after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.");
                var exit = application.WaitForExitAsync(cancellationToken);
                if (!watch)
                {
                    await exit.ConfigureAwait(false);
                    if (application.ExitCode != 0) throw new InvalidOperationException($"The desktop application exited with code {application.ExitCode}.");
                    return;
                }
                while (true)
                {
                    using var generation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var changed = changes.Reader.ReadAsync(generation.Token).AsTask();
                    var serverExit = server?.WaitForExitAsync(generation.Token) ?? Task.Delay(Timeout.Infinite, generation.Token);
                    var finished = await Task.WhenAny(exit, changed, serverExit).ConfigureAwait(false);
                    generation.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (server is not null && finished == serverExit) throw new InvalidOperationException("The frontend development server exited.");
                    if (finished == exit)
                    {
                        await exit.ConfigureAwait(false);
                        // SDK watch can exit on a scoped CSS addition before our file event arrives.
                        if (live is not null && live.ScopesChanged()) break;
                        if (application.ExitCode != 0) throw new InvalidOperationException($"The desktop application exited with code {application.ExitCode}.");
                        return;
                    }
                    await changed.ConfigureAwait(false);
                    if (live is not null)
                    {
                        // Bound coalescing time even when a frontend tool writes continuously.
                        if (!edits.IsEmpty) await Task.Delay(80, cancellationToken).ConfigureAwait(false);
                        var batch = new Dictionary<string, long>(StringComparer.Ordinal);
                        foreach (var path in edits.Keys)
                            if (edits.TryRemove(path, out var changedAt)) batch.Add(path, changedAt);
                        if (await live.UpdateAsync(batch, cancellationToken).ConfigureAwait(false)) break;
                        continue;
                    }
                    await DebounceAsync(changes, cancellationToken).ConfigureAwait(false);
                    try { if (builtInputs == Snapshot(directory, Ignored)) continue; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    Console.WriteLine("[dev] Restarting after a development input changed.");
                    break;
                }
            }
        }
        finally
        {
            if (application is not null) { ProcessRunner.Stop(application); await application.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); application.Dispose(); }
            live?.Dispose();
            if (server is not null) { ProcessRunner.Stop(server); await server.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); server.Dispose(); }
        }
    }

    internal static bool IgnoreDirectory(string name) =>
        name is "bin" or "obj" or "artifacts" or "node_modules" or ".git" or ".netwiv" or ".vs" or ".vite";

    private static string Snapshot(string directory, Func<string, bool> ignored)
    {
        var files = new List<string>();
        var pending = new Stack<string>(); pending.Push(directory);
        while (pending.TryPop(out var current))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                if (ignored(path)) continue;
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Development inputs cannot traverse symbolic links or reparse points.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                else files.Add(path);
            }
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in files.Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(directory, path))); hash.AppendData("\0"u8);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            hash.AppendData(SHA256.HashData(file));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static bool Within(string? directory, string path)
    {
        if (directory is null) return false;
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static async Task DebounceAsync(Channel<bool> changes, CancellationToken cancellationToken)
    {
        do { await Task.Delay(200, cancellationToken).ConfigureAwait(false); } while (changes.Reader.TryRead(out _));
    }

    private static async Task WaitForServerAsync(Process server, string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        try
        {
            while (true)
            {
                if (server.HasExited) throw new InvalidOperationException("The frontend development server exited before it became ready.");
                try { using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false); if (response.IsSuccessStatusCode) return; }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!timeout.IsCancellationRequested) { }
                await Task.Delay(100, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new InvalidOperationException("The frontend development server was not ready within 30 seconds."); }
    }
}
