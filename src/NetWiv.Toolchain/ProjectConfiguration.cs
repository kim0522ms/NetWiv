using System.Diagnostics;
using System.Text.Json;

namespace NetWiv.Toolchain;

public static class ProjectConfiguration
{
    public static async Task<DesktopConfiguration> LoadAsync(string directory, string rid,
        string? configurationPath = null, CancellationToken cancellationToken = default, string buildConfiguration = "Release")
    {
        ToolchainCli.ValidateRid(rid);
        directory = Path.GetFullPath(directory);
        var baseline = DesktopConfiguration.Load(directory);
        if (configurationPath is not null) return Selected(configurationPath);

        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "msbuild", DesktopConfiguration.ResolveChild(directory, baseline.Project),
            "-nologo", "-verbosity:quiet", "-getProperty:NetWivConfigPath,NetWivApplicationRoot",
            "-p:RuntimeIdentifier=" + rid, "-p:Configuration=" + ToolchainCli.EscapeMsBuild(buildConfiguration),
            "-p:NetWivApplicationRoot=" + ToolchainCli.EscapeMsBuild(directory) })
            start.ArgumentList.Add(argument);
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("MSBuild configuration evaluation could not start.");
        using var registration = cancellationToken.Register(() => ProcessRunner.Stop(process));
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        var text = await output.ConfigureAwait(false);
        var errors = await error.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new InvalidOperationException("MSBuild configuration evaluation failed. " + errors.Trim());
        using var document = JsonDocument.Parse(text);
        var selected = document.RootElement.GetProperty("Properties").GetProperty("NetWivConfigPath").GetString();
        return string.IsNullOrWhiteSpace(selected) ? baseline : Selected(selected);

        DesktopConfiguration Selected(string path)
        {
            var result = DesktopConfiguration.Load(directory, path);
            if (!string.Equals(DesktopConfiguration.ResolveChild(directory, baseline.Project),
                DesktopConfiguration.ResolveChild(directory, result.Project), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("A selected configuration must use the same application project as netwiv.conf.json.");
            return result;
        }
    }
}
