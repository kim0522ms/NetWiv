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
                var selections = 0;
                var events = new List<TrayPointerEvent>();
                var activations = new List<TrayActivation>();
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
                    services.Menus.Activated += node => { if (ReferenceEquals(item, node)) selections++; };
                    var icon = services.CreateX11TrayIcon(new() { Icon = image, Menu = menu, Tooltip = "Synthetic tooltip" });
                    icon.Update("changed");
                    icon.Update("changed", menu);
                    icon.SetMenuPolicy(TrayMenuPolicy.PrimaryAndContext);
                    icon.SetIcon(image);
                    if (!icon.InteractionCapabilities.PointerTracking || !icon.InteractionCapabilities.KeyboardActivation)
                        throw new InvalidOperationException("The GTK XEmbed icon lacks input capabilities.");
                    icon.PointerEvent += events.Add;
                    icon.Activated += activations.Add;
                    return icon;
                });
                TrayRectangle? bounds = null;
                await LinuxInteractionChecks.Eventually(async () =>
                {
                    var previous = bounds;
                    bounds = await session.Dispatcher.InvokeAsync(tray.GetRectangle);
                    return bounds is { Size.Width: > 2, Size.Height: > 2 } && bounds == previous;
                }, "XEmbed icon geometry");
                var center = new PhysicalPoint(bounds!.Position.X + bounds.Size.Width / 2, bounds.Position.Y + bounds.Size.Height / 2);
                var shifted = center with { X = center.X + 2 };
                async Task WaitFor(TrayPointerEventKind kind, PhysicalPoint anchor) =>
                    await LinuxInteractionChecks.Eventually(async () => await session.Dispatcher.InvokeAsync(() =>
                        events.Any(e => e.Kind == kind && e.Position == anchor && e.Rectangle == bounds)), $"XEmbed {kind} at its captured position");
                InteractionInput.Move(100, 160);
                InteractionInput.Move(center.X, center.Y);
                await WaitFor(TrayPointerEventKind.Enter, center);
                InteractionInput.Move(shifted.X, shifted.Y);
                await WaitFor(TrayPointerEventKind.Move, shifted);
                await session.Dispatcher.InvokeAsync(() => { tray.SetMenuPolicy(TrayMenuPolicy.None); return true; });
                InteractionInput.Move(100, 160);
                await WaitFor(TrayPointerEventKind.Leave, new(100, 160));
                await session.Dispatcher.InvokeAsync(() =>
                {
                    FocusOwnedPlug();
                    return true;
                });
                InteractionInput.Keys(0xff0d);
                await WaitFor(TrayPointerEventKind.KeyboardActivate, center);
                InteractionInput.Keys(0x20);
                InteractionInput.Keys(0xff67);
                await WaitFor(TrayPointerEventKind.ContextMenu, center);
                await session.Dispatcher.InvokeAsync(() =>
                {
                    if (events.Count(e => e.Kind == TrayPointerEventKind.KeyboardActivate && e.Button == TrayPointerButton.None) != 2 ||
                        !activations.SequenceEqual(new[] { TrayActivation.LeftClick, TrayActivation.LeftClick, TrayActivation.RightClick }))
                        throw new InvalidOperationException("Enter, Space or context key activation was missing or duplicated.");
                    tray.SetMenuPolicy(TrayMenuPolicy.PrimaryAndContext);
                    return true;
                });
                InteractionInput.Click(center.X, center.Y, 1);
                await WaitFor(TrayPointerEventKind.Click, center);
                await InteractionInput.WaitForPopup();
                InteractionInput.Keys(0xff50); InteractionInput.Keys(0xff0d);
                await LinuxInteractionChecks.Eventually(async () => await session.Dispatcher.InvokeAsync(() =>
                    selections == 1), "popup from pointer click");
                await session.Dispatcher.InvokeAsync(() =>
                {
                    if (events.Count(e => e.Kind == TrayPointerEventKind.KeyboardActivate) != 2 ||
                        events.Count(e => e.Button == TrayPointerButton.Left && e.State == TrayPointerButtonState.Released) != 1 ||
                        activations.Count != 4 || activations[^1] != TrayActivation.LeftClick)
                        throw new InvalidOperationException("Pointer click was misclassified as a keyboard action.");
                    tray.SetVisible(false);
                    if (tray.GetRectangle() is not null) throw new InvalidOperationException("Hidden X11 tray reported geometry.");
                    events.Clear();
                    return true;
                });
                InteractionInput.Move(100, 160);
                await session.Dispatcher.InvokeAsync(() => { tray.SetVisible(true); return true; });
                await LinuxInteractionChecks.Eventually(async () => await session.Dispatcher.InvokeAsync(() =>
                    tray.GetRectangle() == bounds), "XEmbed reattachment");
                InteractionInput.Move(center.X, center.Y);
                await WaitFor(TrayPointerEventKind.Enter, center);
                await session.Dispatcher.InvokeAsync(() => { FocusOwnedPlug(); return true; });
                InteractionInput.Keys(0xff0d);
                await WaitFor(TrayPointerEventKind.KeyboardActivate, center);
                await InteractionInput.WaitForPopup();
                InteractionInput.Keys(0xff50); InteractionInput.Keys(0xff0d);
                await LinuxInteractionChecks.Eventually(async () => await session.Dispatcher.InvokeAsync(() =>
                    selections == 2), "popup from keyboard activation after remapping");
                await session.Dispatcher.InvokeAsync(() =>
                {
                    tray.Update("");
                    tray.Dispose();
                    return true;
                });
            }
            catch (Exception error) { failure = error; }
            finally { await session.StopAsync(); }
        });
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        if (!backend.IsNativeStateReleased) throw new InvalidOperationException("Native state retained.");
        Console.WriteLine("PASS GTK fullscreen and BringAllToFront, tray menu replacement, XEmbed geometry, enter/move/leave, Enter/Space/Menu, single click, remap, keyboard popup selection and disposal");
    }

    // The isolated panel contains exactly one GtkPlug created by this test. Deliver
    // keyboard focus directly, independently of the panel's own navigation policy.
    private static void FocusOwnedPlug()
    {
        var list = X11TrayNative.gtk_window_list_toplevels();
        try
        {
            nint plug = 0;
            for (var entry = list; entry != 0; entry = Marshal.ReadIntPtr(entry, IntPtr.Size))
            {
                var widget = Marshal.ReadIntPtr(entry);
                if (LinuxMenuNative.g_type_check_instance_is_a(widget, X11TrayNative.gtk_plug_get_type()) == 0 ||
                    LinuxMenuNative.gtk_widget_get_mapped(widget) == 0) continue;
                if (plug != 0) throw new InvalidOperationException("The test requires a single mapped tray plug.");
                plug = widget;
            }
            if (plug == 0) throw new InvalidOperationException("Owned GtkPlug missing.");
            var xdisplay = X11TrayNative.gdk_x11_display_get_xdisplay(LinuxNative.gdk_display_get_default());
            XSetInputFocus(xdisplay, gtk_plug_get_id(plug), 2, 0);
            XSync(xdisplay, 0);
        }
        finally { TestNative.g_list_free(list); }
    }
    [LibraryImport("libgtk-3.so.0")] private static partial nuint gtk_plug_get_id(nint plug);
    [LibraryImport("libX11.so.6")] private static partial int XSetInputFocus(nint display, nuint window, int revert, nuint time);
    [LibraryImport("libX11.so.6")] private static partial int XSync(nint display, int discard);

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
