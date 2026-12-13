using System.Diagnostics;

namespace NetWiv.Toolchain;

public static class ProcessRunner
{
    public static Process Start(ToolCommand command, string directory, string? developmentUrl = null, bool suppressBrowserRefresh = false)
    {
        return Start(command, directory, developmentUrl, suppressBrowserRefresh, null);
    }

    internal static Process Start(ToolCommand command, string directory, string? developmentUrl, bool suppressBrowserRefresh,
        IReadOnlyDictionary<string, string>? environment)
    {
        command.Validate();
        var info = new ProcessStartInfo(command.FileName) { WorkingDirectory = directory, UseShellExecute = false };
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        if (developmentUrl is not null) info.Environment["NETWIV_DESKTOP_DEV_URL"] = developmentUrl;
        if (suppressBrowserRefresh) info.Environment["DOTNET_WATCH_SUPPRESS_BROWSER_REFRESH"] = "1";
        if (environment is not null)
            foreach (var pair in environment) info.Environment[pair.Key] = pair.Value;
        return Process.Start(info) ?? throw new InvalidOperationException("The subprocess could not be started.");
    }

    public static async Task RunAsync(ToolCommand command, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Start(command, directory);
        using var registration = cancellationToken.Register(() => Stop(process));
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new InvalidOperationException($"Command '{command.FileName}' exited with code {process.ExitCode}.");
    }

    internal static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
    }
}
