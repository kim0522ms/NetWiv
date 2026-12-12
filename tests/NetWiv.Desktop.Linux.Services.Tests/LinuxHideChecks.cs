using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static class LinuxHideChecks
{
    internal static async Task VerifyAsync(DesktopSession session, LinuxDesktopServices services, DesktopWindow first,
        DesktopWindow second, Action<bool, string> check)
    {
        var menus = services.Menus;
        MenuRoot? root = null;
        MenuNode? ancestor = null, command = null;
        MenuAttachment? attachment = null;
        var handle = ((INativeWindowHandle)first.Host).Handle;
        await first.SetVisibleAsync(true); await second.SetVisibleAsync(true);
        try
        {
            await session.Dispatcher.InvokeAsync(() =>
            {
                check(menus.SupportedActions.Contains(MenuAction.Hide) && !menus.SupportedActions.Contains(MenuAction.HideOthers),
                    "GTK exposes owned-window Hide without inventing HideOthers support");
                root = menus.CreateMenu(); ancestor = menus.CreateSubmenu("Disabled Hide ancestor");
                ancestor.Update(ancestor.State with { Enabled = false });
                command = menus.CreateItem(new() { Text = "Hide owned window", Action = MenuAction.Hide });
                ancestor.SetItems(command); root.SetItems(ancestor);
                attachment = menus.Attach(root, (INativeWindowHandle)first.Host);
                var bar = Child(TestNative.gtk_bin_get_child(handle), 0);
                TestNative.gtk_menu_item_activate(Child(TestNative.gtk_menu_item_get_submenu(Child(bar, 0)), 0));
                check(TestNative.gtk_widget_get_visible(handle) != 0 && TestNative.gtk_widget_get_visible(((INativeWindowHandle)second.Host).Handle) != 0,
                    "native GTK Hide below a disabled ancestor leaves both owned windows visible");
                root.SetItems(ancestor, command);
                TestNative.gtk_menu_item_activate(Child(Child(TestNative.gtk_bin_get_child(handle), 0), 1));
                check(TestNative.gtk_widget_get_visible(handle) == 0 && TestNative.gtk_widget_get_visible(((INativeWindowHandle)second.Host).Handle) != 0,
                    "enabled GTK Hide alias hides exactly its attached window");
                return true;
            });
            check(!(await first.GetSnapshotAsync()).Visible && (await second.GetSnapshotAsync()).Visible,
                "GTK Hide is reflected in the public OS-observed window snapshots");
            await first.SetVisibleAsync(true);
            await session.Dispatcher.InvokeAsync(() =>
            {
                command!.Update(command.State with { Enabled = false });
                TestNative.gtk_menu_item_activate(Child(Child(TestNative.gtk_bin_get_child(handle), 0), 1));
                check(TestNative.gtk_widget_get_visible(handle) != 0, "native GTK Hide rejects a disabled direct alias");
                return true;
            });
            await VerifyRetainedPopup(session, services, first, second, check);
        }
        finally
        {
            await session.Dispatcher.InvokeAsync(() =>
            {
                attachment?.Dispose();
                if (root is not null && ancestor is not null && command is not null) menus.ReleaseDetached(root, ancestor, command);
                return true;
            });
            await first.SetVisibleAsync(true);
        }
    }
    private static async Task VerifyRetainedPopup(DesktopSession session, LinuxDesktopServices services, DesktopWindow first,
        DesktopWindow second, Action<bool, string> check)
    {
        var menus = services.Menus;
        MenuRoot? root = null;
        MenuNode? ancestor = null, command = null;
        var handle = ((INativeWindowHandle)first.Host).Handle;
        await session.Dispatcher.InvokeAsync(() =>
        {
            root = menus.CreateMenu(); ancestor = menus.CreateSubmenu("Retained Hide ancestor");
            command = menus.CreateItem(new() { Text = "Retained Hide command", Action = MenuAction.Hide });
            ancestor.SetItems(command); root.SetItems(ancestor);
            menus.Popup(root, (INativeWindowHandle)first.Host);
            var popup = MenuLifetimeChecks.FindPopup("Retained Hide ancestor");
            if (popup == 0) throw new InvalidOperationException("The owned retained Hide popup is missing.");
            var row = Child(TestNative.gtk_menu_item_get_submenu(Child(popup, 0)), 0);
            void StaysVisible(string message)
            {
                TestNative.gtk_menu_item_activate(row);
                check(TestNative.gtk_widget_get_visible(handle) != 0, message);
            }
            ancestor.Update(ancestor.State with { Enabled = false });
            StaysVisible("retained GTK popup rechecks its now-disabled ancestor before native Hide");
            root.SetItems(ancestor, command);
            StaysVisible("another enabled alias cannot authorize a retained disabled popup occurrence");
            ancestor.Update(ancestor.State with { Enabled = true });
            command.Update(command.State with { Action = MenuAction.None });
            StaysVisible("retained GTK popup cannot execute an old Hide role after the logical role changes");
            command.Update(command.State with { Action = MenuAction.Hide });
            root.SetItems(command);
            StaysVisible("retained GTK popup rejects its removed path even when the same command remains enabled elsewhere");
            root.SetItems(ancestor, command);
            TestNative.gtk_menu_item_activate(row);
            check(TestNative.gtk_widget_get_visible(handle) == 0 && TestNative.gtk_widget_get_visible(((INativeWindowHandle)second.Host).Handle) != 0,
                "retained GTK popup admits the exact re-enabled path and hides only its owned window");
            TestNative.gtk_menu_shell_deactivate(popup);
            return true;
        });
        await LinuxInteractionChecks.Eventually(async () => await session.Dispatcher.InvokeAsync(() => menus.TryReleaseDetached(root!, ancestor!, command!)),
            "retained Hide popup terminal cleanup");
        await first.SetVisibleAsync(true);
    }
    private static nint Child(nint container, int index)
    {
        var list = TestNative.gtk_container_get_children(container);
        try
        {
            var child = list;
            for (var i = 0; child != 0 && i < index; i++) child = Marshal.ReadIntPtr(child, IntPtr.Size);
            return child != 0 ? Marshal.ReadIntPtr(child) : throw new InvalidOperationException("The owned GTK menu child is missing.");
        }
        finally { TestNative.g_list_free(list); }
    }
}
