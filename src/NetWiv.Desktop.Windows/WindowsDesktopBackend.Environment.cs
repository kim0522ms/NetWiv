using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows;

public sealed partial class WindowsDesktopBackend : IDesktopEnvironmentHost
{
    private readonly HashSet<WindowsWindow> _hiddenWindows = [];
    DesktopCapabilities IDesktopEnvironmentHost.Capabilities => DesktopCapabilities.Monitors | DesktopCapabilities.ApplicationVisibility
        | DesktopCapabilities.CurrentMonitor | DesktopCapabilities.MonitorFromPoint;

    public ValueTask<IReadOnlyList<DesktopMonitor>> GetMonitorsAsync() => Dispatcher.InvokeAsync<IReadOnlyList<DesktopMonitor>>(() => CaptureMonitorsNative().Monitors);

    private MonitorEnumeration CaptureMonitorsNative()
    {
        var result = new MonitorEnumeration(this);
        GCHandle owner = GCHandle.Alloc(result);
        try
        {
            bool completed;
            unsafe { completed = NativeMethods.EnumDisplayMonitors(0, 0, &ReadMonitor, GCHandle.ToIntPtr(owner)); }
            if (result.Failure is { } failure) throw new InvalidOperationException("Monitor enumeration failed.", failure);
            NativeMethods.Check(completed);
            return result;
        }
        finally { owner.Free(); }
    }

    public ValueTask<DesktopMonitor?> GetCurrentMonitorAsync(IWindowHost window) => Dispatcher.InvokeAsync(() =>
    {
        if (window is not WindowsWindow host || !_windows.Contains(host) || !host.IsAlive) throw new ArgumentException("The window is not a live top-level window from this Windows session.", nameof(window));
        nint monitor = NativeMethods.MonitorFromWindow(host.Handle, 2);
        return CaptureMonitorsNative().ByHandle.GetValueOrDefault(monitor);
    });

    public ValueTask<DesktopMonitor?> GetMonitorFromPointAsync(PhysicalPoint point) => Dispatcher.InvokeAsync(() =>
    {
        nint monitor = NativeMethods.MonitorFromPoint(new Point { X = point.X, Y = point.Y }, 0);
        return monitor == 0 ? null : CaptureMonitorsNative().ByHandle.GetValueOrDefault(monitor);
    });

    public async ValueTask HideApplicationAsync()
    {
        await Dispatcher.InvokeAsync(() =>
        {
            foreach (WindowsWindow window in _windows.ToArray())
            {
                if (!NativeMethods.IsWindowVisible(window.Handle)) continue;
                _hiddenWindows.Add(window);
                NativeMethods.ShowWindow(window.Handle, 0);
            }
            return true;
        }).ConfigureAwait(false);
    }

    public async ValueTask ShowApplicationAsync()
    {
        await Dispatcher.InvokeAsync(() =>
        {
            foreach (WindowsWindow window in _hiddenWindows)
                if (window.Handle != 0) NativeMethods.ShowWindow(window.Handle, 8);
            _hiddenWindows.Clear();
            return true;
        }).ConfigureAwait(false);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ReadMonitor(nint monitor, nint dc, nint bounds, nint data)
    {
        using var execution = UiExecutionContext.Suppress();
        var owner = (MonitorEnumeration)GCHandle.FromIntPtr(data).Target!;
        try
        {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            NativeMethods.Check(NativeMethods.GetMonitorInfo(monitor, ref info));
            // Query the same per-monitor-aware HWND DPI contract used for real windows.
            // The probe is invisible, owns no WebView, and is destroyed before returning.
            nint probe = NativeMethods.CreateWindow(0, owner.Backend.WindowClassName, "", 0x80000000,
                info.Monitor.Left, info.Monitor.Top, 1, 1, 0, 0, NativeMethods.GetModuleHandle(null), 0);
            if (probe == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            uint dpi;
            try { dpi = NativeMethods.GetDpiForWindow(probe); }
            finally { NativeMethods.Check(NativeMethods.DestroyWindow(probe)); }
            if (dpi == 0) throw new InvalidOperationException("Windows did not return monitor DPI.");
            var captured = new DesktopMonitor("monitor-" + (owner.Monitors.Count + 1), new(info.Monitor.Left, info.Monitor.Top),
                new(info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top), new(info.Work.Left, info.Work.Top),
                new(info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top), dpi / 96d, (info.Flags & 1) != 0);
            owner.Monitors.Add(captured);
            owner.ByHandle.Add(monitor, captured);
            return 1;
        }
        catch (Exception error) { owner.Failure = error; return 0; }
    }

    private sealed class MonitorEnumeration(WindowsDesktopBackend backend)
    {
        internal WindowsDesktopBackend Backend { get; } = backend;
        internal List<DesktopMonitor> Monitors { get; } = [];
        internal Dictionary<nint, DesktopMonitor> ByHandle { get; } = [];
        internal Exception? Failure;
    }
}
