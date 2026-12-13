using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;

internal static partial class AppearanceChecks
{
    internal static void Run()
    {
        Exception? failure = null;
        var backend = new LinuxDesktopBackend();
        using var app = DesktopApplication.CreateBuilder(backend).Build();
        app.Run(async session =>
        {
            try
            {
                var window = await session.CreateWindowAsync(new() { Id = "overlay", Title = "Initial" },
                    new() { Source = new Uri("about:blank"), BackgroundColor = new(20, 20, 20, 128) });
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while ((await window.WebView.GetSnapshotAsync()).Loading) await Task.Delay(20, deadline.Token);
                await window.SetTitleBarStyleAsync(WindowTitleBarStyle.Overlay);
                await window.SetTitleAsync("Native overlay");
                await window.SetResizableAsync(false);
                await session.Dispatcher.InvokeAsync(() =>
                {
                    var top = ((INativeWindowHandle)window.Host).Handle;
                    var layers = gtk_container_get_children(gtk_bin_get_child(top));
                    try
                    {
                        var header = Marshal.ReadIntPtr(Marshal.ReadIntPtr(layers, IntPtr.Size));
                        if (gtk_widget_get_visible(header) == 0 || Marshal.PtrToStringUTF8(gtk_header_bar_get_title(header)) != "Native overlay")
                            throw new InvalidOperationException("Overlay title did not follow the top-level title.");
                    }
                    finally { g_list_free(layers); }
                    return true;
                });
                if ((await window.GetSnapshotAsync()).Decorated) throw new InvalidOperationException("Overlay retained system decorations.");
                await window.SetDecorationsAsync(true);
                if (!(await window.GetSnapshotAsync()).Decorated) throw new InvalidOperationException("Native title bar was not restored.");
                await window.SetTitleBarStyleAsync(WindowTitleBarStyle.Overlay);
                await window.SetTitleBarStyleAsync(WindowTitleBarStyle.Hidden);
                var features = await window.GetCapabilitiesAsync();
                var wayland = !backend.SupportsWindowFocusPolicy;
                if (wayland)
                {
                    if ((features & (WindowCapabilities.Position | WindowCapabilities.AlwaysOnTop | WindowCapabilities.Focusable | WindowCapabilities.Effects)) != 0)
                        throw new InvalidOperationException("Wayland advertised an unavailable desktop capability.");
                    var interactions = await window.GetInteractionCapabilitiesAsync();
                    if ((interactions & (WindowInteractionCapabilities.CursorPosition | WindowInteractionCapabilities.CursorGrab |
                        WindowInteractionCapabilities.Workspaces | WindowInteractionCapabilities.Attention)) != 0)
                        throw new InvalidOperationException("Wayland advertised an unavailable interaction.");
                    await Reject(() => window.SetFocusableAsync(false));
                    await Reject(() => window.SetCursorPositionAsync(new(40, 40)));
                    await Reject(() => window.SetCursorGrabAsync(CursorGrabMode.Confined));
                    await Reject(() => window.SetAttentionAsync(UserAttentionKind.Informational, true));
                    await Reject(() => window.SetPositionAsync(new(40, 40)));
                    await Reject(() => window.CenterAsync());
                    await Reject(() => window.SetAlwaysOnTopAsync(true));
                    await Reject(() => window.SetVisibleOnAllWorkspacesAsync(true));
                }
                if ((features & WindowCapabilities.Effects) != 0)
                {
                    await window.SetEffectsAsync(WindowEffect.Blur);
                    await VerifyBlur(true);
                    await window.SetEffectsAsync(WindowEffect.None);
                    await VerifyBlur(false);
                }
                else await Reject(() => window.SetEffectsAsync(WindowEffect.Blur));
                Console.WriteLine($"PASS overlay, title binding, restoration and window/interaction capability enforcement (Wayland={wayland}, blur protocol={features.HasFlag(WindowCapabilities.Effects)})");

                async Task VerifyBlur(bool expected)
                {
                    await session.Dispatcher.InvokeAsync(() =>
                    {
                        var handle = FeatureNative.gtk_widget_get_window(((INativeWindowHandle)window.Host).Handle);
                        var atom = AppearanceGtk.gdk_atom_intern("_KDE_NET_WM_BLUR_BEHIND_REGION", 0);
                        var result = AppearanceGtk.gdk_property_get(handle, atom, 0, 0, 4, 0, out _, out _, out _, out var bytes);
                        if (bytes != 0) Native.g_free(bytes);
                        if ((result != 0) != expected) throw new InvalidOperationException("Blur property state mismatch.");
                        return true;
                    });
                }
            }
            catch (Exception error) { failure = error; }
            finally { await session.StopAsync(); }
        });
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (LinuxWindow.CallbackRootCount != 0 || !backend.IsNativeStateReleased) throw new InvalidOperationException("GTK lifetime leak.");
    }

    private static async Task Reject(Func<ValueTask> action)
    {
        try { await action(); }
        catch (NotSupportedException) { return; }
        throw new InvalidOperationException("Unavailable request was accepted.");
    }

    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_visible(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_header_bar_get_title(nint widget);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
}
