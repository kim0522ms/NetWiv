using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

public sealed partial class LinuxDesktopBackend : IDesktopEnvironmentHost
{
    private readonly HashSet<LinuxWindow> hiddenByApplication = [];
    public DesktopCapabilities Capabilities => DesktopCapabilities.Monitors | DesktopCapabilities.ApplicationVisibility | DesktopCapabilities.CurrentMonitor | DesktopCapabilities.MonitorFromPoint;
    public ValueTask<IReadOnlyList<DesktopMonitor>> GetMonitorsAsync() => Dispatcher.InvokeAsync(ReadMonitors);
    private static IReadOnlyList<DesktopMonitor> ReadMonitors()
    {
        var display = FeatureNative.gdk_display_get_default();
        var primary = EnvironmentNative.gdk_display_get_primary_monitor(display);
        var result = new List<DesktopMonitor>();
        for (var index = 0; index < EnvironmentNative.gdk_display_get_n_monitors(display); index++)
        {
            var monitor = EnvironmentNative.gdk_display_get_monitor(display, index);
            EnvironmentNative.gdk_monitor_get_geometry(monitor, out var geometry);
            EnvironmentNative.gdk_monitor_get_workarea(monitor, out var work);
            var scale = EnvironmentNative.gdk_monitor_get_scale_factor(monitor);
            result.Add(new DesktopMonitor("monitor" + index.ToString(System.Globalization.CultureInfo.InvariantCulture), new(checked(geometry.X * scale), checked(geometry.Y * scale)),
                new(checked(geometry.Width * scale), checked(geometry.Height * scale)), new(checked(work.X * scale), checked(work.Y * scale)), new(checked(work.Width * scale), checked(work.Height * scale)), scale, monitor == primary));
        }
        return result;
    }
    public ValueTask<DesktopMonitor?> GetCurrentMonitorAsync(IWindowHost window) => Dispatcher.InvokeAsync(() =>
    {
        if (window is not LinuxWindow host || !_windows.Contains(host)) throw new ArgumentException("A live GTK window from this backend is required.", nameof(window));
        var display = FeatureNative.gdk_display_get_default();
        var nativeWindow = FeatureNative.gtk_widget_get_window(host.Handle);
        if (nativeWindow == 0) return null;
        var monitor = EnvironmentNative.gdk_display_get_monitor_at_window(display, nativeWindow);
        var monitors = ReadMonitors();
        for (var i = 0; i < monitors.Count; i++) if (EnvironmentNative.gdk_display_get_monitor(display, i) == monitor) return monitors[i];
        return null;
    });
    public ValueTask<DesktopMonitor?> GetMonitorFromPointAsync(PhysicalPoint point) => Dispatcher.InvokeAsync(() =>
    {
        var display = FeatureNative.gdk_display_get_default();
        var monitors = ReadMonitors();
        for (var i = 0; i < monitors.Count; i++)
        {
            var monitor = monitors[i];
            if (point.X < monitor.Position.X || point.Y < monitor.Position.Y || point.X >= (long)monitor.Position.X + monitor.Size.Width || point.Y >= (long)monitor.Position.Y + monitor.Size.Height) continue;
            var logical = DpiCoordinates.ToLogical(point, monitor.ScaleFactor);
            if (EnvironmentNative.gdk_display_get_monitor_at_point(display, checked((int)logical.X), checked((int)logical.Y)) == EnvironmentNative.gdk_display_get_monitor(display, i)) return monitor;
        }
        return null;
    });
    public async ValueTask HideApplicationAsync() => await Dispatcher.InvokeAsync(() =>
    {
        foreach (var window in _windows) if (window.HideForApplication()) hiddenByApplication.Add(window);
        return true;
    });
    public async ValueTask ShowApplicationAsync() => await Dispatcher.InvokeAsync(() =>
    {
        foreach (var window in hiddenByApplication) window.ShowForApplication();
        hiddenByApplication.Clear(); return true;
    });
}
internal sealed partial class LinuxWindow : IWebViewBrowsingDataHost
{
    internal bool HideForApplication()
    {
        if (_closed || FeatureNative.gtk_widget_get_visible(_window) == 0) return false;
        Native.gtk_widget_hide(_window); return true;
    }
    internal void ShowForApplication() { if (!_closed) FeatureNative.gtk_widget_show(_window); }
    public BrowsingDataKinds SupportedDataKinds => BrowsingDataKinds.All;
    public async ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds)
    {
        if ((kinds & ~BrowsingDataKinds.All) != 0) throw new ArgumentOutOfRangeException(nameof(kinds));
        var operation = await _owner.Dispatcher.InvokeAsync(() => StartClear(kinds));
        await operation.ConfigureAwait(false);
    }
    private unsafe Task StartClear(BrowsingDataKinds kinds)
    {
        EnsureLive();
        if (kinds == BrowsingDataKinds.None) return Task.CompletedTask;
        uint types = 0;
        if (kinds.HasFlag(BrowsingDataKinds.Cookies)) types |= 1 << 8;
        if (kinds.HasFlag(BrowsingDataKinds.Cache)) types |= 3;
        if (kinds.HasFlag(BrowsingDataKinds.LocalStorage)) types |= 1 << 4;
        if (kinds.HasFlag(BrowsingDataKinds.IndexedDb)) types |= 1 << 6;
        var manager = Native.g_object_ref(EnvironmentNative.webkit_web_context_get_website_data_manager(_context));
        var operation = new ClearOperation(_owner, manager);
        var root = CreateRoot(operation);
        _owner.BeginNativeOperation();
        EnvironmentNative.webkit_website_data_manager_clear(manager, types, 0, 0, (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&Cleared, root);
        return operation.Completion.Task;
    }
    private sealed record ClearOperation(LinuxDesktopBackend Backend, nint Manager)
    { internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Cleared(nint manager, nint result, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var operation = (ClearOperation)GCHandle.FromIntPtr(data).Target!;
        try
        {
            if (EnvironmentNative.webkit_website_data_manager_clear_finish(manager, result, out var error) != 0) operation.Completion.TrySetResult();
            else { if (error != 0) Native.g_error_free(error); operation.Completion.TrySetException(new IOException("WebKit browsing-data deletion failed.")); }
        }
        catch (Exception error) { operation.Completion.TrySetException(error); }
        finally { Native.g_object_unref(operation.Manager); FreeRoot(data); operation.Backend.EndNativeOperation(); }
    }
}
internal static partial class EnvironmentNative
{
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_display_get_monitor_at_window(nint display, nint window);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_display_get_monitor_at_point(nint display, int x, int y);
    [LibraryImport("libgdk-3.so.0")] internal static partial int gdk_display_get_n_monitors(nint display);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_display_get_monitor(nint display, int index);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_display_get_primary_monitor(nint display);
    [LibraryImport("libgdk-3.so.0")] internal static partial void gdk_monitor_get_geometry(nint monitor, out FeatureNative.Rectangle rect);
    [LibraryImport("libgdk-3.so.0")] internal static partial void gdk_monitor_get_workarea(nint monitor, out FeatureNative.Rectangle rect);
    [LibraryImport("libgdk-3.so.0")] internal static partial int gdk_monitor_get_scale_factor(nint monitor);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] internal static partial nint webkit_web_context_get_website_data_manager(nint context);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] internal static partial void webkit_website_data_manager_clear(nint manager, uint kinds, long time, nint cancellable, nint callback, nint data);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] internal static partial int webkit_website_data_manager_clear_finish(nint manager, nint result, out nint error);
}
