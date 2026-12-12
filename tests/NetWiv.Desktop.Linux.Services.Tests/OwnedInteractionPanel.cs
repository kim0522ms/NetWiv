using System.Diagnostics;

internal sealed class OwnedInteractionPanel : IAsyncDisposable
{
    private Process? process;
    internal uint ProcessId => checked((uint)(process?.Id ?? throw new ObjectDisposedException(nameof(OwnedInteractionPanel))));
    private OwnedInteractionPanel() { }
    internal static async Task<OwnedInteractionPanel> StartAsync()
    {
        var root = Environment.GetEnvironmentVariable("NETWIV_TEST_INTERACTION_SESSION");
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root) || Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") != "1")
            throw new InvalidOperationException("Use the dedicated private X11 interaction helper.");
        if (await InteractionBus.HasWatcher()) throw new InvalidOperationException("The dedicated session must not already have a watcher.");
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? "";
        if (!Path.GetFullPath(config).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Panel settings must stay inside the owned interaction fixture.");
        var folder = Directory.CreateDirectory(Path.Combine(config, "xfce4", "xfconf", "xfce-perchannel-xml"));
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "xfce4-panel.xml"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <channel name="xfce4-panel" version="1.0">
              <property name="configver" type="int" value="2"/>
              <property name="panels" type="array"><value type="int" value="1"/>
                <property name="panel-1" type="empty">
                  <property name="position" type="string" value="p=6;x=640;y=16"/>
                  <property name="length" type="uint" value="100"/>
                  <property name="size" type="uint" value="32"/>
                  <property name="position-locked" type="bool" value="true"/>
                  <property name="plugin-ids" type="array"><value type="int" value="1"/></property>
                </property>
              </property>
              <property name="plugins" type="empty"><property name="plugin-1" type="string" value="systray"/></property>
            </channel>
            """);
        var panel = new OwnedInteractionPanel();
        try { await panel.Start(); return panel; } catch { await panel.DisposeAsync(); throw; }
    }
    private async Task Start()
    {
        process = Process.Start(new ProcessStartInfo("xfce4-panel") { ArgumentList = { "--disable-wm-check" }, UseShellExecute = false })
            ?? throw new InvalidOperationException("The owned panel could not start.");
        await LinuxInteractionChecks.Eventually(async () => !process.HasExited && await InteractionBus.HasWatcher(), "owned watcher startup");
        var pid = await InteractionBus.ProcessId(await InteractionBus.WatcherOwner());
        var owned = false;
        for (var depth = 0; depth < 16 && pid > 1; depth++)
        {
            if (pid == process.Id) { owned = true; break; }
            var status = await File.ReadAllLinesAsync($"/proc/{pid}/status");
            pid = uint.Parse(status.Single(line => line.StartsWith("PPid:", StringComparison.Ordinal)).AsSpan(5).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        }
        if (!owned || process.HasExited) throw new InvalidOperationException("The watcher is not owned by this fixture's panel process.");
    }
    internal async Task RestartAsync() { await Stop(); await Start(); }
    private async Task Stop()
    {
        if (process is null) return;
        if (!process.HasExited)
        {
            using var quit = Process.Start(new ProcessStartInfo("xfce4-panel") { ArgumentList = { "--quit" }, UseShellExecute = false })
                ?? throw new InvalidOperationException("The owned panel quit request could not start.");
            await quit.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        process.Dispose(); process = null;
        await LinuxInteractionChecks.Eventually(async () => !await InteractionBus.HasWatcher(), "owned watcher release");
    }
    public async ValueTask DisposeAsync()
    {
        try { await Stop(); }
        finally
        {
            if (process is { } child)
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
                child.Dispose(); process = null;
            }
        }
    }
}
