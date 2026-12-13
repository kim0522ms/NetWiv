using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;
using NetWiv.Desktop.Services;

internal static partial class X11PanelChecks
{
    internal static void Run()
    {
        if (Environment.GetEnvironmentVariable("NETWIV_TEST_INTERACTION_SESSION") is null)
            throw new InvalidOperationException("Use an isolated X11 session with an owned XEmbed tray.");
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Exception? failure = null;
        app.Run(async session =>
        {
            try
            {
                await using var services = await session.Dispatcher.InvokeAsync(() => new LinuxDesktopServices(session.Dispatcher));
                await CheckWindowActions(session, services);
                var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var clicked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var tray = await session.Dispatcher.InvokeAsync(() =>
                {
                    if (!services.IsX11TrayAvailable || !services.Menus.SupportedActions.Contains(MenuAction.Quit))
                        throw new InvalidOperationException("Missing XEmbed tray or GTK quit action.");
                    const string id = "org.example.Synthetic.desktop";
                    if (services.IsLauncherAvailable)
                    {
                        services.SetLauncherProgress(id, .5);
                        services.SetLauncherBadge(id, 19);
                        services.SetLauncherProgress(id, null);
                        services.SetLauncherBadge(id, null);
                    }
                    else
                    {
                        try { services.SetLauncherBadge(id, 1); throw new InvalidOperationException("Missing launcher accepted."); }
                        catch (PlatformNotSupportedException) { }
                    }
                    var image = new PixelBuffer(24, 24, Enumerable.Repeat((byte)255, 24 * 24 * 4).ToArray());
                    MenuLifetimeChecks.VerifyTray(services, image, (ok, detail) => { if (!ok) throw new InvalidOperationException(detail); });
                    var menu = services.Menus.CreateMenu();
                    var item = services.Menus.CreateItem(new() { Text = "Synthetic XEmbed action", Action = MenuAction.BringAllToFront });
                    var quit = services.Menus.CreateItem(new() { Action = MenuAction.Quit, Text = "Exit" });
                    menu.SetItems(item, quit);
                    services.Menus.Activated += node => { if (ReferenceEquals(item, node)) selected.TrySetResult(); };
                    var icon = services.CreateX11TrayIcon(new() { Icon = image, Menu = menu, Tooltip = "Synthetic tooltip" });
                    icon.Update("changed");
                    icon.Update("changed", menu);
                    icon.SetMenuPolicy(TrayMenuPolicy.PrimaryAndContext);
                    icon.SetIcon(image);
                    icon.PointerEvent += pointer =>
                    {
                        if (pointer is { Button: TrayPointerButton.Left, State: TrayPointerButtonState.Released, Rectangle: not null })
                            clicked.TrySetResult();
                    };
                    return icon;
                });
                TrayRectangle? bounds = null;
                await LinuxInteractionChecks.Eventually(async () =>
                {
                    var previous = bounds;
                    bounds = await session.Dispatcher.InvokeAsync(tray.GetRectangle);
                    return bounds is { Size.Width: > 2, Size.Height: > 2 } && bounds == previous;
                }, "XEmbed icon geometry");
                InteractionInput.Click(bounds!.Position.X + bounds.Size.Width / 2, bounds.Position.Y + bounds.Size.Height / 2, 1);
                await clicked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(200);
                InteractionInput.Keys(0xff50); InteractionInput.Keys(0xff0d);
                await selected.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await session.Dispatcher.InvokeAsync(() =>
                {
                    tray.Update("");
                    tray.SetVisible(false);
                    if (tray.GetRectangle() is not null) throw new InvalidOperationException("Hidden X11 tray reported geometry.");
                    tray.Dispose();
                    return true;
                });
            }
            catch (Exception error) { failure = error; }
            finally { await session.StopAsync(); }
        });
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (!backend.IsNativeStateReleased) throw new InvalidOperationException("Native state retained.");
        Console.WriteLine("PASS GTK fullscreen and BringAllToFront, tray menu replacement, XEmbed icon geometry, primary click, popup selection and disposal");
    }

    private static async Task CheckWindowActions(DesktopSession session, LinuxDesktopServices services)
    {
        var window = await session.CreateWindowAsync(new() { Id = "menu-fullscreen" }, new() { Source = new Uri("about:blank") });
        await LinuxInteractionChecks.Eventually(async () => !(await window.WebView.GetSnapshotAsync()).Loading, "GTK WebView startup");
        var second = await session.CreateWindowAsync(new() { Id = "menu-other" }, new() { Source = new Uri("about:blank") });
        await LinuxInteractionChecks.Eventually(async () => !(await second.WebView.GetSnapshotAsync()).Loading, "second GTK WebView startup");
        var handle = ((INativeWindowHandle)window.Host).Handle;
        var sibling = ((INativeWindowHandle)second.Host).Handle;
        var attachment = await session.Dispatcher.InvokeAsync(() =>
        {
            var menu = services.Menus.CreateMenu();
            menu.SetItems(services.Menus.CreateItem(new() { Text = "Fullscreen", Action = MenuAction.Fullscreen }),
                services.Menus.CreateItem(new() { Text = "Bring all", Action = MenuAction.BringAllToFront }));
            return services.Menus.AttachApplication(menu);
        });
        foreach (var source in new[] { handle, sibling })
        {
            await session.Dispatcher.InvokeAsync(() =>
            {
                var bar = First(TestNative.gtk_bin_get_child(source));
                TestNative.gtk_menu_item_activate(First(bar, next: true));
                return true;
            });
            var other = source == sibling ? handle : sibling;
            await LinuxInteractionChecks.Eventually(async () => await session.Dispatcher.InvokeAsync(() => Above(source, other)), "invoking GTK window raised last");
        }
        await second.CloseAsync();
        foreach (var fullscreen in new[] { true, false })
        {
            await session.Dispatcher.InvokeAsync(() =>
            {
                var bar = First(TestNative.gtk_bin_get_child(handle));
                TestNative.gtk_menu_item_activate(First(bar));
                return true;
            });
            await LinuxInteractionChecks.Eventually(async () => ((await window.GetSnapshotAsync()).State == WindowState.Fullscreen) == fullscreen, "native fullscreen menu role");
        }
        await session.Dispatcher.InvokeAsync(() => { attachment.Dispose(); return true; });
        await window.CloseAsync();

        static nint First(nint container, bool next = false)
        {
            var items = TestNative.gtk_container_get_children(container);
            if (items == 0) throw new InvalidOperationException("GTK menu item missing.");
            try
            {
                var row = next ? Marshal.ReadIntPtr(items, IntPtr.Size) : items;
                return row != 0 ? Marshal.ReadIntPtr(row) : throw new InvalidOperationException("Second GTK menu item missing.");
            }
            finally { TestNative.g_list_free(items); }
        }
    }

    private static bool Above(nint first, nint second)
    {
        var a = LinuxMenuNative.gtk_widget_get_window(first);
        var b = LinuxMenuNative.gtk_widget_get_window(second);
        var stack = gdk_screen_get_window_stack(gdk_screen_get_default());
        int indexA = -1, indexB = -1, index = 0;
        try
        {
            for (var entry = stack; entry != 0; entry = Marshal.ReadIntPtr(entry, IntPtr.Size))
            {
                var native = Marshal.ReadIntPtr(entry);
                if (native == a) indexA = index;
                if (native == b) indexB = index;
                LinuxNative.g_object_unref(native);
                index++;
            }
            // _NET_CLIENT_LIST_STACKING lists windows from bottom to top.
            return indexB >= 0 && indexA > indexB;
        }
        finally { TestNative.g_list_free(stack); }
    }
    [LibraryImport("libgdk-3.so.0")] private static partial nint gdk_screen_get_default();
    [LibraryImport("libgdk-3.so.0")] private static partial nint gdk_screen_get_window_stack(nint screen);
}
