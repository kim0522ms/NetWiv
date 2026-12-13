using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;
using NetWiv.Desktop.Services;

internal static class SwayPlacementChecks
{
    internal static void Run(bool input)
    {
        var backend = new LinuxDesktopBackend();
        using var app = DesktopApplication.CreateBuilder(backend).Build();
        app.Run(async session =>
        {
            try
            {
                var blank = new WebViewOptions { Source = new Uri("about:blank") };
                var window = await session.CreateWindowAsync(new() { Title = "Placement: [title=.*]; exit" }, blank);
                var host = window.Host;
                await LinuxInteractionChecks.Eventually(async () => await Workspace() is > 0, "first Sway map");
                int start = await Workspace(), destination = start == 2 ? 3 : 2;
                await Reject<ArgumentOutOfRangeException>(() => backend.MoveToSwayWorkspaceAsync(host, 0));
                await Reject<OperationCanceledException>(() => backend.MoveToSwayWorkspaceAsync(host, destination, new(true)));
                await Reject<NotSupportedException>(() => window.SetVisibleOnAllWorkspacesAsync(true));
                var original = Environment.GetEnvironmentVariable("SWAYSOCK");
                var directory = Directory.CreateTempSubdirectory();
                try
                {
                    Environment.SetEnvironmentVariable("SWAYSOCK", null);
                    await Reject<NotSupportedException>(() => backend.MoveToSwayWorkspaceAsync(host, destination));
                    using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    var path = Path.Combine(directory.FullName, "ipc");
                    listener.Bind(new UnixDomainSocketEndPoint(path));
                    listener.Listen();
                    Environment.SetEnvironmentVariable("SWAYSOCK", path);
                    await Reject<NotSupportedException>(() => backend.MoveToSwayWorkspaceAsync(host, destination));
                }
                finally
                {
                    Environment.SetEnvironmentVariable("SWAYSOCK", original);
                    directory.Delete();
                }
                await session.HideAsync();
                await Reject<InvalidOperationException>(() => backend.MoveToSwayWorkspaceAsync(host, destination));
                await session.ShowAsync();
                var other = await session.CreateWindowAsync(new() { Id = "other", Title = "Placement: [title=.*]; exit" }, blank);
                await Reject<InvalidOperationException>(() => backend.MoveToSwayWorkspaceAsync(host, destination));
                var closed = other.Host;
                await other.DisposeAsync();
                await Reject<ArgumentException>(() => backend.MoveToSwayWorkspaceAsync(closed, destination));
                await LinuxInteractionChecks.Eventually(async () => (await Workspaces()).SequenceEqual([start]), "unchanged workspace after rejection");
                var extra = await session.Dispatcher.InvokeAsync(() =>
                {
                    var widget = Native.gtk_window_new(0);
                    Native.gtk_window_set_title(widget, "Placement: [title=.*]; exit");
                    Native.gtk_widget_show_all(widget);
                    return widget;
                });
                try
                {
                    await LinuxInteractionChecks.Eventually(async () => (await Workspaces()).Count == 2, "second GTK toplevel");
                    await Reject<InvalidOperationException>(() => backend.MoveToSwayWorkspaceAsync(host, destination));
                }
                finally { await session.Dispatcher.InvokeAsync(() => { Native.gtk_widget_destroy(extra); return true; }); }
                await LinuxInteractionChecks.Eventually(async () => (await Workspaces()).Count == 1, "extra toplevel removal");
                await backend.MoveToSwayWorkspaceAsync(host, destination);
                if (await Workspace() != destination) throw new InvalidOperationException("Workspace did not change.");
                await backend.MoveToSwayWorkspaceAsync(host, destination);
                await backend.MoveToSwayWorkspaceAsync(host, start);
                if (await Workspace() != start) throw new InvalidOperationException("Window did not return.");
                Console.WriteLine("PASS Sway placement, return, cancellation, peer and ownership guards.");
                await PanelMenu(session, host, input);
            }
            finally { await session.StopAsync(); }
        });
    }

    private static async Task<int> Workspace() => (await Workspaces()).SingleOrDefault();
    private static async Task<List<int>> Workspaces()
    {
        using var probe = Process.Start(new ProcessStartInfo("swaymsg", "-r -t get_tree")
            { UseShellExecute = false, RedirectStandardOutput = true })!;
        using var tree = await JsonDocument.ParseAsync(probe.StandardOutput.BaseStream);
        await probe.WaitForExitAsync();
        if (probe.ExitCode != 0) throw new InvalidOperationException("Could not inspect Sway placement.");
        var matches = new List<int>();
        Find(tree.RootElement, -1);
        return matches;

        void Find(JsonElement node, int workspace)
        {
            if (node.TryGetProperty("num", out var num)) workspace = num.GetInt32();
            if (node.TryGetProperty("pid", out var pid) && pid.GetInt32() == Environment.ProcessId) matches.Add(workspace);
            foreach (var child in node.GetProperty("nodes").EnumerateArray().Concat(node.GetProperty("floating_nodes").EnumerateArray()))
                Find(child, workspace);
        }
    }

    private static async Task PanelMenu(DesktopSession session, IWindowHost host, bool input)
    {
        if ((await InteractionBus.Items()).Length != 0) throw new InvalidOperationException("Run with a dedicated, empty panel.");
        await using var services = await session.Dispatcher.InvokeAsync(() => new LinuxDesktopServices(session.Dispatcher));
        const string label = "Owned Wayland command";
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.Dispatcher.InvokeAsync(() =>
        {
            var menu = services.Menus.CreateMenu();
            var action = services.Menus.CreateItem(new() { Text = label });
            menu.SetItems(action);
            services.Menus.Activated += item => { if (ReferenceEquals(item, action)) selected.TrySetResult(); };
            var tray = services.CreateTrayIcon(new() { Icon = new PixelBuffer(1, 1, [255, 0, 0, 255]), Menu = menu });
            var retained = services.Menus.NativeReferenceCount;
            try { services.Menus.Popup(menu, (INativeWindowHandle)host, new(10, 10)); throw new InvalidOperationException("Global coordinates were accepted."); }
            catch (NotSupportedException) { }
            try { tray.GetRectangle(); throw new InvalidOperationException("AppIndicator fabricated a tray rectangle."); }
            catch (NotSupportedException) { }
            if (retained != services.Menus.NativeReferenceCount) throw new InvalidOperationException("Rejected popup retained its snapshot.");
            return true;
        });
        await LinuxInteractionChecks.Eventually(async () => (await InteractionBus.Items()).Length == 1, "panel registration");
        string item = (await InteractionBus.Items()).Single(), path = await InteractionBus.ItemProperty(item, "Menu");
        string destination = item[..item.IndexOf('/')];
        if (await InteractionBus.ProcessId(destination) != Environment.ProcessId)
            throw new InvalidOperationException("The panel item belongs to another process.");
        var command = (await InteractionBus.Layout(item, path)).Find(label);
        if (!command.Visible || !command.Enabled) throw new InvalidOperationException("Missing panel menu command.");
        if (input) Console.WriteLine("READY select the owned Wayland command on the test panel");
        else await InteractionBus.Call(destination, path, "com.canonical.dbusmenu", "Event",
            $"({command.Id}, 'clicked', <0>, uint32 0)", _ => true);
        await selected.Task.WaitAsync(TimeSpan.FromSeconds(input ? 30 : 5));
        Console.WriteLine("PASS Wayland global coordinate refusal and panel D-Bus menu activation.");
    }

    private static async Task Reject<T>(Func<ValueTask> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}
