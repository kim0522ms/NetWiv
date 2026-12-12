using System.Diagnostics;
using NetWiv.Toolchain;

internal static class ConsumerProcess
{
    internal static ProcessStartInfo CreateStartInfo(ToolCommand command, string directory)
    {
        command.Validate();
        var info = new ProcessStartInfo(command.FileName) { WorkingDirectory = directory, UseShellExecute = false };
        foreach (var argument in command.Arguments) info.ArgumentList.Add(argument);
        // Only fixture children ignore a host override; their NuGet.Config selects a fresh cache.
        info.Environment.Remove("NUGET_PACKAGES");
        // The SDK caches local tool paths by version, even after a previous fixture was deleted.
        if (command.FileName == "dotnet" && command.Arguments is ["tool", "restore" or "run", ..])
            info.Environment["DOTNET_CLI_HOME"] = Path.Combine(directory, ".netwiv", "cli");
        return info;
    }

    internal static async Task RunAsync(ToolCommand command, string directory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(CreateStartInfo(command, directory)) ?? throw new InvalidOperationException("Cannot start the consumer fixture.");
        try { await process.WaitForExitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            throw;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0) throw new InvalidOperationException("Consumer command exited with code " + process.ExitCode + ".");
    }
}
