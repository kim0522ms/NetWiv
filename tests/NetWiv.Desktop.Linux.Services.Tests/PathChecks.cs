using System.Diagnostics;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;
using NetWiv.Desktop.Services;

internal static class PathChecks
{
    internal static bool TryRun(string[] arguments)
    {
        if (arguments is not ["--synthetic-paths", var mode]) return false;
        var home = Environment.GetEnvironmentVariable("HOME")!;
        var backend = new LinuxDesktopBackend();
        using var app = DesktopApplication.CreateBuilder(backend).Build();
        var completed = false;
        app.Run(async session =>
        {
            await using (var services = await session.Dispatcher.InvokeAsync(() => new LinuxDesktopServices(session.Dispatcher)))
            {
                var bin = mode == "absolute" ? Path.Combine(home, "relocated-bin") : Path.Combine(home, ".local", "bin");
                var data = mode == "absolute" ? Path.Combine(home, "relocated-data") : Path.Combine(home, ".local", "share");
                if (services.GetDirectory(DesktopFolder.Executable) != bin || services.GetDirectory(DesktopFolder.Font) != Path.Combine(data, "fonts")
                    || Directory.Exists(bin) || Directory.Exists(data))
                    throw new InvalidOperationException("XDG executable/font paths did not honor absolute overrides, relative fallback or query-only semantics.");
                completed = true;
            }
            session.RequestStop();
        });
        if (!completed || !backend.IsNativeStateReleased) throw new InvalidOperationException("The isolated native path check did not complete cleanup.");
        return true;
    }

    internal static async Task VerifyAsync()
    {
        var home = Path.Combine(Path.GetTempPath(), "netwiv-paths-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            foreach (var mode in new[] { "absolute", "relative" })
            {
                var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The path fixture has no executable.");
                var start = new ProcessStartInfo(executable) { UseShellExecute = false };
                if (Path.GetFileNameWithoutExtension(executable) == "dotnet") start.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
                start.ArgumentList.Add("--synthetic-paths"); start.ArgumentList.Add(mode);
                start.Environment["HOME"] = home;
                start.Environment["XDG_BIN_HOME"] = mode == "absolute" ? Path.Combine(home, "relocated-bin") : "relative-bin";
                start.Environment["XDG_DATA_HOME"] = mode == "absolute" ? Path.Combine(home, "relocated-data") : "relative-data";
                start.Environment.Remove("NETWIV_TEST_PRIVATE_DBUS_CHILD");
                using var child = Process.Start(start) ?? throw new InvalidOperationException("The isolated path child did not start.");
                try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch { if (!child.HasExited) child.Kill(); throw; }
                if (child.ExitCode != 0) throw new InvalidOperationException("The isolated XDG path child failed.");
            }
        }
        finally { Directory.Delete(home, true); }
    }
}
