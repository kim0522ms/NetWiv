using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class MenuLifetimeChecks
{
    internal static async Task VerifyAsync(DesktopSession session, LinuxDesktopServices services, Action<bool, string> check)
    {
        var parent = await session.CreateWindowAsync(new() { Id = "menu-lifetime", Title = "Synthetic menu lifetime", Width = 240, Height = 140 },
            new WebViewOptions { Source = new Uri("about:blank") });
        var menus = services.Menus;
        var baseline = await session.Dispatcher.InvokeAsync(() => (nodes: menus.RetainedNodeCount, references: menus.NativeReferenceCount));
        MenuNode? stale = null;
        var staleCalls = 0;
        void Activated(MenuNode node) { if (ReferenceEquals(node, stale)) staleCalls++; }
        await session.Dispatcher.InvokeAsync(() =>
        {
            menus.Activated += Activated;
            var root = menus.CreateMenu(); stale = menus.CreateItem(new() { Text = "Synthetic stale native activation" }); root.SetItems(stale);
            var attachment = menus.Attach(root, (INativeWindowHandle)parent.Host);
            var widget = Child(Child(gtk_bin_get_child(((INativeWindowHandle)parent.Host).Handle), 0), 0);
            gtk_menu_item_activate(widget); // Captures an identity and queues the application event.
            attachment.Dispose(); menus.ReleaseDetached(root, stale);
            return true;
        });
        await session.Dispatcher.InvokeAsync(() => { menus.Activated -= Activated; check(staleCalls == 0, "released menu identity rejects queued native activation"); return true; });

        MenuRoot? popup = null;
        MenuNode? oldItem = null, replacement = null;
        await session.Dispatcher.InvokeAsync(() =>
        {
            popup = menus.CreateMenu(); oldItem = menus.CreateItem(new() { Text = "Synthetic pinned popup old" });
            replacement = menus.CreateItem(new() { Text = "Synthetic pinned popup replacement" }); popup.SetItems(oldItem);
            menus.Popup(popup, (INativeWindowHandle)parent.Host);
            var native = FindPopup();
            if (native == 0) throw new InvalidOperationException("The synthetic GTK popup projection was not created.");
            popup.SetItems(replacement);
            check(Label(Child(native, 0)) == "Synthetic pinned popup old" && ReferenceEquals(popup.Items.Single(), replacement), "active native popup retains its original snapshot across graph mutation");
            check(!menus.TryReleaseDetached(oldItem), "native popup pins detached snapshot nodes");
            gtk_menu_shell_deactivate(native);
            check(!menus.TryReleaseDetached(oldItem), "popup pin remains until deferred native disposal completes");
            return true;
        });
        var released = false;
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit && !released;)
        {
            released = await session.Dispatcher.InvokeAsync(() => menus.TryReleaseDetached(oldItem!));
            if (!released) await Task.Delay(25);
        }
        if (!released) throw new TimeoutException("The closed GTK popup retained its exact snapshot nodes.");
        await session.Dispatcher.InvokeAsync(() =>
        {
            menus.ReleaseDetached(popup!, replacement!);
            check(menus.RetainedNodeCount == baseline.nodes && menus.NativeReferenceCount == baseline.references, "native popup closure releases snapshot and root pins exactly once");
            return true;
        });
        await parent.CloseAsync();
    }

    internal static void VerifyTray(LinuxDesktopServices services, PixelBuffer image, Action<bool, string> check)
    {
        var menus = services.Menus;
        var baseline = (nodes: menus.RetainedNodeCount, references: menus.NativeReferenceCount);
        var first = menus.CreateMenu(); var one = menus.CreateItem(new() { Text = "Synthetic first tray graph" }); first.SetItems(one);
        var second = menus.CreateMenu(); var two = menus.CreateItem(new() { Text = "Synthetic second tray graph" }); second.SetItems(two);
        var bad = menus.CreateMenu();
        var control = menus.CreateItem(new() { Text = "Control collision", Shortcut = new(ShortcutKey.K, ShortcutModifiers.Control) });
        var primary = menus.CreateItem(new() { Text = "Primary collision", Shortcut = new(ShortcutKey.K, ShortcutModifiers.Primary) }); bad.SetItems(control, primary);
        using (var tray = services.CreateTrayIcon(new() { Icon = image, Menu = first }))
        {
            RejectAttached(first, one);
            try { tray.Update("", bad); throw new InvalidOperationException("A colliding tray graph was accepted."); }
            catch (InvalidOperationException error) when (!error.Message.StartsWith("A colliding", StringComparison.Ordinal)) { }
            menus.ReleaseDetached(bad, control, primary);
            RejectAttached(first, one);
            tray.Update("", second);
            menus.ReleaseDetached(first, one);
            RejectAttached(second, two);
            check(true, "AppIndicator graph preparation failure preserves old root pin and successful update transfers ownership");
            tray.Update("");
            check(menus.NativeReferenceCount == baseline.references, "Removing an AppIndicator menu releases its native root");
            tray.Update("", second);
            RejectAttached(second, two);
        }
        menus.ReleaseDetached(second, two);
        check(menus.RetainedNodeCount == baseline.nodes && menus.NativeReferenceCount == baseline.references, "AppIndicator disposal releases native menu root pin");

        void RejectAttached(MenuRoot root, MenuNode item)
        {
            try { menus.ReleaseDetached(root, item); throw new InvalidOperationException("A live tray graph was released."); }
            catch (InvalidOperationException error) when (!error.Message.StartsWith("A live", StringComparison.Ordinal)) { }
        }
    }

    internal static nint FindPopup(string firstLabel = "Synthetic pinned popup old")
    {
        var windows = gtk_window_list_toplevels();
        try
        {
            for (var item = windows; item != 0; item = Marshal.ReadIntPtr(item, IntPtr.Size))
                if (Find(Marshal.ReadIntPtr(item), 0) is var menu && menu != 0) return menu;
            return 0;
        }
        finally { g_list_free(windows); }

        nint Find(nint widget, int depth)
        {
            if (depth > 8 || g_type_check_instance_is_a(widget, gtk_container_get_type()) == 0) return 0;
            if (g_type_check_instance_is_a(widget, gtk_menu_get_type()) != 0 && Label(Child(widget, 0)) == firstLabel) return widget;
            var children = gtk_container_get_children(widget);
            try
            {
                for (var item = children; item != 0; item = Marshal.ReadIntPtr(item, IntPtr.Size))
                    if (Find(Marshal.ReadIntPtr(item), depth + 1) is var found && found != 0) return found;
                return 0;
            }
            finally { g_list_free(children); }
        }
    }
    private static nint Child(nint widget, int index)
    {
        var children = gtk_container_get_children(widget);
        try
        {
            var item = children;
            for (var i = 0; item != 0 && i < index; i++) item = Marshal.ReadIntPtr(item, IntPtr.Size);
            return item == 0 ? 0 : Marshal.ReadIntPtr(item);
        }
        finally { g_list_free(children); }
    }
    private static string? Label(nint widget) => widget == 0 ? null : Marshal.PtrToStringUTF8(gtk_menu_item_get_label(widget));
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_list_toplevels();
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nuint gtk_container_get_type();
    [LibraryImport("libgtk-3.so.0")] private static partial nuint gtk_menu_get_type();
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_menu_item_get_label(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_menu_item_activate(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_menu_shell_deactivate(nint menu);
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_type_check_instance_is_a(nint widget, nuint type);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
}
