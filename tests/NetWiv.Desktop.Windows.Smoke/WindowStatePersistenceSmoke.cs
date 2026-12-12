using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Extensions;
using NetWiv.Desktop.Windows;
using NetWiv.Desktop.Windows.Interop;
using PersistedWindowPlacement = NetWiv.Desktop.Extensions.WindowPlacement;

internal static partial class Program
{
    private static readonly WindowState[] PersistedStates = [WindowState.Normal, WindowState.Maximized, WindowState.Fullscreen, WindowState.Minimized];

    private static void RunWindowStatePersistence()
    {
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Window-state acceptance requires the published application executable.");
        string nonce = Guid.NewGuid().ToString("N");
        string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "netwiv-window-state-" + nonce)).FullName;
        try
        {
            foreach (string phase in new[] { "save", "restore" })
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (string argument in new[] { "--window-state-phase", phase, root, nonce }) start.ArgumentList.Add(argument);
                using Process child = Process.Start(start) ?? throw new InvalidOperationException("The owned window-state process did not launch.");
                Task<string> output = child.StandardOutput.ReadToEndAsync(), errors = child.StandardError.ReadToEndAsync();
                try
                {
                    AssertRestartExecutable(child);
                    if (child.Id == Environment.ProcessId)
                        throw new InvalidOperationException("Window-state restore did not use a distinct process.");
                    child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90)).GetAwaiter().GetResult();
                    if (child.ExitCode != 0)
                    {
                        Console.Error.Write(errors.GetAwaiter().GetResult());
                        throw new InvalidOperationException("The owned window-state " + phase + " process failed.");
                    }
                    _ = output.GetAwaiter().GetResult();
                }
                finally { StopOwnedRestartProcess(child); }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void RunWindowStatePhase(string phase, string root, string nonce)
    {
        if (phase is not ("save" or "restore") || !Guid.TryParseExact(nonce, "N", out _) ||
            Path.GetFileName(root) != "netwiv-window-state-" + nonce || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("Invalid owned window-state phase.");
        using var watchdog = new Timer(_ => Environment.Exit(124), null, TimeSpan.FromSeconds(80), Timeout.InfiniteTimeSpan);
        using var files = new ScopedFileSystem(root, FilePermissions.Read | FilePermissions.Write);
        var store = new WindowStateStore(files);
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using DesktopApplication app = builder.Build();
        Task startup = Task.CompletedTask;
        try { app.Run(session => new ValueTask(startup = Exercise(session))); }
        finally
        {
            try { startup.GetAwaiter().GetResult(); }
            finally { store.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        }

        async Task Exercise(DesktopSession session)
        {
            try
            {
                var monitors = await session.GetMonitorsAsync();
                var primary = monitors.FirstOrDefault(m => m.Primary) ?? throw new InvalidOperationException("A primary work area is required.");
                var baseline = new PhysicalPoint(primary.WorkAreaPosition.X + 45, primary.WorkAreaPosition.Y + 45);
                var page = new WebViewOptions
                {
                    ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html",
                        Encoding.UTF8.GetBytes("<!doctype html><title>Owned window-state fixture</title>")))
                };
                foreach (WindowState state in PersistedStates)
                {
                    string id = "persist-" + state.ToString().ToLowerInvariant();
                    DesktopWindow window = await session.CreateWindowAsync(new WindowOptions
                    {
                        Id = id, Title = "Owned window-state fixture", Width = 300, Height = 220,
                        Position = baseline, Visible = true
                    }, page);
                    nint handle = ((INativeWindowHandle)window.Host).Handle;
                    if (phase == "save")
                    {
                        await using var tracker = await store.TrackAsync(window);
                        var desiredSize = new LogicalSize(426, 284);
                        var desiredPosition = new PhysicalPoint(baseline.X + 20, baseline.Y + 25);
                        await window.SetSizeAsync(desiredSize);
                        await window.SetPositionAsync(desiredPosition);
                        WindowSnapshot normal = await AwaitWindowState(window, WindowState.Normal, desiredSize, desiredPosition);
                        await AssertNativePlacement(session, window, handle, WindowState.Normal);
                        await tracker.SaveAsync();
                        if (state != WindowState.Normal) await window.SetStateAsync(state);
                        await AwaitWindowState(window, state);
                        await AssertNativePlacement(session, window, handle, state);
                        // Close before saving: the tracker's retained native snapshots must survive owner teardown.
                        await window.CloseAsync();
                        await tracker.SaveAsync();
                        var saved = await store.LoadAsync(id) ?? throw new InvalidOperationException("Window state was not persisted.");
                        RequirePlacement(saved, normal.ClientSize, normal.Position, state);
                    }
                    else
                    {
                        var saved = await store.LoadAsync(id) ?? throw new InvalidOperationException("The earlier process did not save window state.");
                        var result = await store.RestoreAsync(window, monitors);
                        if (!result.Found || result.Unavailable != WindowStateFields.None ||
                            result.Applied != (WindowStateFields.Size | WindowStateFields.Position | WindowStateFields.State))
                            throw new InvalidOperationException("Restore did not report the supported persisted fields.");
                        var restoredState = state == WindowState.Minimized ? WindowState.Normal : state;
                        await AwaitWindowState(window, restoredState,
                            restoredState == WindowState.Normal ? saved.NormalClientSize : null,
                            restoredState == WindowState.Normal ? saved.NormalPosition : null);
                        await AssertNativePlacement(session, window, handle, restoredState);
                        await window.SetStateAsync(WindowState.Normal);
                        await AwaitWindowState(window, WindowState.Normal, saved.NormalClientSize, saved.NormalPosition);
                        await AssertNativePlacement(session, window, handle, WindowState.Normal);
                        await window.CloseAsync();
                    }
                    if (NativeDragFixture.WindowExists(handle)) throw new InvalidOperationException("A persisted-state window survived close.");
                }
                await HiddenUndecoratedWindow();
                if (phase == "save")
                {
                    var farAway = new PhysicalPoint(checked(monitors.Max(m => m.Position.X + m.Size.Width) + 4096),
                        checked(monitors.Max(m => m.Position.Y + m.Size.Height) + 4096));
                    await store.SaveAsync("persist-offscreen", new(new(426, 284), farAway, primary.ScaleFactor, WindowState.Normal, true, true));
                    await store.SaveAsync("persist-missing-monitor", new(new(426, 284), baseline, primary.ScaleFactor, WindowState.Normal, true, true));
                }
                else
                {
                    await RejectUnavailablePosition("persist-offscreen", monitors);
                    // Public API monitor input models a missing display; no physical display configuration is changed.
                    await RejectUnavailablePosition("persist-missing-monitor", []);
                }
                if (await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0)
                    throw new InvalidOperationException("The window-state fixture retained a native window.");

                async Task RejectUnavailablePosition(string id, IReadOnlyList<DesktopMonitor> available)
                {
                    var window = await session.CreateWindowAsync(new WindowOptions { Id = id, Width = 300, Height = 220, Position = baseline }, page);
                    nint handle = ((INativeWindowHandle)window.Host).Handle;
                    var before = await window.GetSnapshotAsync();
                    var result = await store.RestoreAsync(window, available, WindowStateFields.Position);
                    if (!result.Found || result.Applied != WindowStateFields.None || result.Unavailable != WindowStateFields.Position)
                        throw new InvalidOperationException("An unavailable persisted position was reported as applied.");
                    var after = await window.GetSnapshotAsync();
                    if (before.Position != after.Position || before.ClientSize != after.ClientSize || !after.Visible)
                        throw new InvalidOperationException("An unavailable display moved or hid the owned window.");
                    await AssertNativePlacement(session, window, handle, WindowState.Normal);
                    await window.CloseAsync();
                }

                async Task HiddenUndecoratedWindow()
                {
                    const string id = "persist-hidden-undecorated";
                    var window = await session.CreateWindowAsync(new WindowOptions
                    { Id = id, Width = 300, Height = 220, Position = baseline, Visible = true, Decorated = true }, page);
                    nint handle = ((INativeWindowHandle)window.Host).Handle;
                    if (phase == "save")
                    {
                        await using var tracker = await store.TrackAsync(window);
                        await window.SetDecorationsAsync(false);
                        await window.SetSizeAsync(new(426, 284));
                        await window.SetPositionAsync(new(baseline.X + 20, baseline.Y + 25));
                        await window.SetVisibleAsync(false);
                        var snapshot = await AwaitWindowState(window, WindowState.Normal, new(426, 284));
                        await AssertNativePlacement(session, window, handle, WindowState.Normal, visible: false, decorated: false);
                        await window.CloseAsync();
                        await tracker.SaveAsync();
                        var saved = await store.LoadAsync(id) ?? throw new InvalidOperationException("Hidden/undecorated state was not persisted.");
                        RequirePlacement(saved, snapshot.ClientSize, snapshot.Position, WindowState.Normal);
                        if (saved.Visible || saved.Decorated)
                            throw new InvalidOperationException("Tracking lost hidden/undecorated flags through close.");
                    }
                    else
                    {
                        var saved = await store.LoadAsync(id) ?? throw new InvalidOperationException("The earlier process did not save hidden/undecorated state.");
                        if (saved.Visible || saved.Decorated) throw new InvalidOperationException("Persisted hidden/undecorated flags changed between processes.");
                        var restored = await store.RestoreAsync(window, monitors, WindowStateFields.All);
                        if (!restored.Found || restored.Applied != WindowStateFields.All || restored.Unavailable != WindowStateFields.None)
                            throw new InvalidOperationException("Visibility/decorations restore did not report all supported fields.");
                        await AwaitWindowState(window, WindowState.Normal, saved.NormalClientSize, saved.NormalPosition);
                        await AssertNativePlacement(session, window, handle, WindowState.Normal, visible: false, decorated: false);
                        await window.CloseAsync();
                    }
                    if (NativeDragFixture.WindowExists(handle)) throw new InvalidOperationException("A hidden persisted-state window survived close.");
                }
            }
            finally { await session.StopAsync(); }
        }
    }

    private static void RequirePlacement(PersistedWindowPlacement saved, LogicalSize size, PhysicalPoint? position, WindowState state)
    {
        if (saved.NormalClientSize != size)
            throw new InvalidOperationException("Tracking lost normal client size through " + state + " and close.");
        if (saved.NormalPosition != position)
            throw new InvalidOperationException("Tracking lost normal position through " + state + " and close.");
        if (saved.State != state)
            throw new InvalidOperationException("Tracking lost final " + state + " state through close.");
    }

    private static async Task<WindowSnapshot> AwaitWindowState(DesktopWindow window, WindowState state,
        LogicalSize? size = null, PhysicalPoint? position = null)
    {
        var deadline = Stopwatch.StartNew();
        do
        {
            var snapshot = await window.GetSnapshotAsync();
            if (snapshot.State == state && (size is null ||
                DpiCoordinates.ToPhysical(snapshot.ClientSize, snapshot.ScaleFactor) == DpiCoordinates.ToPhysical(size.Value, snapshot.ScaleFactor)) &&
                (position is null || snapshot.Position == position)) return snapshot;
            await Task.Delay(25);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(5));
        throw new InvalidOperationException("The owned window did not reach its expected persisted geometry/state.");
    }

    private static async Task AssertNativePlacement(DesktopSession session, DesktopWindow window, nint handle, WindowState state,
        bool visible = true, bool decorated = true)
    {
        var snapshot = await window.GetSnapshotAsync();
        await session.Dispatcher.InvokeAsync(() =>
        {
            NativeMethods.Check(NativeMethods.GetWindowRect(handle, out Rect outer));
            NativeMethods.Check(NativeMethods.GetClientRect(handle, out Rect client));
            var size = DpiCoordinates.ToPhysical(snapshot.ClientSize, snapshot.ScaleFactor);
            if (snapshot.State != state || snapshot.Position != new PhysicalPoint(outer.Left, outer.Top) ||
                size.Width != client.Right - client.Left || size.Height != client.Bottom - client.Top ||
                NativeMethods.IsIconic(handle) != (state == WindowState.Minimized) || snapshot.Visible != visible ||
                NativeMethods.IsWindowVisible(handle) != visible)
                throw new InvalidOperationException("The typed persisted state disagreed with native Win32 geometry/visibility.");
            uint style = unchecked((uint)NativeMethods.GetWindowLongPtr(handle, -16));
            if (state == WindowState.Maximized ? !NativeMethods.IsZoomed(handle) : NativeMethods.IsZoomed(handle))
                throw new InvalidOperationException("The persisted maximize state disagreed with Win32.");
            if (state == WindowState.Fullscreen)
            {
                var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
                NativeMethods.Check(NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromWindow(handle, 2), ref monitor));
                if ((style & (0x00C00000u | 0x00040000u)) != 0 || outer.Left != monitor.Monitor.Left || outer.Top != monitor.Monitor.Top ||
                    outer.Right != monitor.Monitor.Right || outer.Bottom != monitor.Monitor.Bottom)
                    throw new InvalidOperationException("Fullscreen restore did not fill its native monitor without decorations.");
            }
            else if (snapshot.Decorated != decorated || ((style & 0x00C00000u) == 0x00C00000u) != decorated)
                throw new InvalidOperationException("Restore did not apply the requested native decorations.");
            return true;
        });
    }
}
