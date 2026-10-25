using System.Diagnostics;
using NetWiv.Desktop;

namespace NetWiv.Desktop.Integration;

/// <summary>Restarts only the explicitly configured installed application after the core's native pump returns.</summary>
public sealed class DesktopRestartHandler(DesktopAppIdentity identity) : IDesktopRestartHandler
{
    public DesktopRestartPlan CreatePlan(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var snapshot = arguments.ToArray();
        ValidateArguments(snapshot);
        return new(identity.ExecutablePath, Array.AsReadOnly(snapshot));
    }

    public void Restart(DesktopRestartPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!Path.IsPathFullyQualified(plan.ExecutablePath) ||
            !string.Equals(Path.GetFullPath(plan.ExecutablePath), identity.ExecutablePath, comparison))
            throw new ArgumentException("Restart can launch only the configured installed application.", nameof(plan));
        ValidateArguments(plan.Arguments);
        using var process = Process.Start(identity.CreateStartInfo(plan.Arguments))
            ?? throw new IOException("The operating system did not create the restarted application process.");
    }

    private static void ValidateArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count > 128 || arguments.Sum(argument => argument?.Length ?? 0) > 16 * 1024)
            throw new ArgumentException("Restart arguments exceed the launch size limit.", nameof(arguments));
        foreach (var argument in arguments) DesktopAppIdentity.ValidateText(argument, nameof(arguments), 8192, allowEmpty: true);
    }
}
