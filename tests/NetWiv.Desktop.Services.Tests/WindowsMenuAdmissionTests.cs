using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class WindowsMenuAdmissionTests
{
    internal static void Run(TestDispatcher dispatcher)
    {
        var first = CreateWindowExW(0, "STATIC", "NetWiv command admission fixture", 0x00CF0000, 0, 0, 64, 64, 0, 0, 0, 0);
        var second = CreateWindowExW(0, "STATIC", "NetWiv command alias fixture", 0x00CF0000, 0, 0, 64, 64, 0, 0, 0, 0);
        Check.That(first != 0 && second != 0, "Owned command admission windows must be created.");
        try
        {
            using var services = new WindowsDesktopServices(dispatcher);
            var root = services.Menus.CreateMenu();
            var disabled = services.Menus.CreateSubmenu("Changing ancestor");
            var enabled = services.Menus.CreateSubmenu("Enabled alias");
            var item = services.Menus.CreateItem(new() { Text = "Owned minimize", Action = MenuAction.Minimize, Shortcut = new(ShortcutKey.F22, ShortcutModifiers.None) });
            disabled.SetItems(item); enabled.SetItems(item); root.SetItems(disabled);
            using var attachment = services.Menus.Attach(root, new WindowHandle(first));
            var command = GetMenuItemID(GetSubMenu(GetMenu(first), 0), 0);
            var activations = 0;
            services.Menus.Activated += _ => activations++;

            QueueCommand(first, command);
            item.Update(item.State with { Enabled = false });
            DispatchQueuedCommand(first);
            AssertSystemCommand(first, false);
            dispatcher.Drain();
            Check.That(activations == 0, "An item disabled after its native command was queued must not activate.");

            item.Update(item.State with { Enabled = true });
            QueueCommand(first, command);
            disabled.Update(disabled.State with { Enabled = false });
            DispatchQueuedCommand(first);
            AssertSystemCommand(first, false);
            dispatcher.Drain();
            Check.That(activations == 0, "An ancestor disabled after queueing must block both the native role and managed event.");

            root.SetItems(disabled, enabled);
            QueueCommand(first, command);
            DispatchQueuedCommand(first);
            AssertSystemCommand(first, false);
            var enabledCommand = GetMenuItemID(GetSubMenu(GetMenu(first), 1), 0);
            Check.That(enabledCommand != command, "Different ancestor paths require distinct native IDs even when they share one logical node.");
            QueueCommand(first, enabledCommand);
            DispatchQueuedCommand(first);
            AssertSystemCommand(first, true);
            dispatcher.Drain();
            Check.That(activations == 1, "A shared command enabled through another occurrence in this snapshot must remain active.");
            Check.That(services.PreTranslateMessage(first, 0x100, 0x85, 0), "An accelerator must target an enabled alias rather than the first disabled path.");
            AssertSystemCommand(first, true);
            dispatcher.Drain();
            Check.That(activations == 2, "The enabled-path accelerator must activate once.");

            root.SetItems(disabled);
            var otherRoot = services.Menus.CreateMenu(); otherRoot.SetItems(enabled);
            using var otherAttachment = services.Menus.Attach(otherRoot, new WindowHandle(second));
            QueueCommand(first, command); DispatchQueuedCommand(first); AssertSystemCommand(first, false);
            QueueCommand(second, enabledCommand); DispatchQueuedCommand(second); AssertSystemCommand(second, true);
            dispatcher.Drain();
            Check.That(activations == 3, "An enabled alias in another window must neither enable the disabled attachment nor become globally disabled.");

            using var driver = new WindowsMenuDriver();
            using var disabledPopup = driver.Prepare(services.Menus.Build(root), true);
            driver.ExecuteCommand(disabledPopup, disabledPopup.Commands.Keys.Single(), first);
            AssertSystemCommand(first, false);
            using var enabledPopup = driver.Prepare(services.Menus.Build(otherRoot), true);
            driver.ExecuteCommand(enabledPopup, enabledPopup.Commands.Keys.Single(), first);
            AssertSystemCommand(first, true);

            root.SetItems(disabled, enabled);
            item.Update(item.State with { Action = MenuAction.Hide, Shortcut = null });
            driver.ExecuteCommand(enabledPopup, enabledPopup.Commands.Keys.Single(), first);
            AssertSystemCommand(first, false);
            ShowWindow(first, 4); ShowWindow(second, 4); // SW_SHOWNOACTIVATE; fixture windows only.
            Check.That(IsWindowVisible(first) && IsWindowVisible(second), "Owned hide fixtures must be visible before native command admission.");
            QueueCommand(first, command); DispatchQueuedCommand(first);
            Check.That(IsWindowVisible(first), "A disabled alias must not execute native Hide.");
            QueueCommand(first, enabledCommand); DispatchQueuedCommand(first);
            Check.That(!IsWindowVisible(first) && IsWindowVisible(second), "Hide must affect only the admitted owned window.");
            ShowWindow(first, 4);
            QueueCommand(first, enabledCommand);
            item.Update(item.State with { Enabled = false });
            DispatchQueuedCommand(first);
            Check.That(IsWindowVisible(first), "Disabling after queueing must suppress native Hide.");
        }
        finally { if (first != 0) DestroyWindow(first); if (second != 0) DestroyWindow(second); }
    }

    private static void QueueCommand(nint window, uint command) =>
        Check.That(PostMessageW(window, 0x111, command, 0), "The owned native command must be queued before graph mutation.");
    private static void DispatchQueuedCommand(nint window)
    {
        Check.That(PeekMessageW(out var message, window, 0x111, 0x111, 1), "The stale queued WM_COMMAND must still be present.");
        DispatchMessageW(in message);
    }
    private static void AssertSystemCommand(nint window, bool expected)
    {
        var found = PeekMessageW(out var message, window, 0x112, 0x112, 1);
        Check.That(found == expected && (!found || message.WParam == 0xF020),
            "Effective-enabled admission must run before posting the native minimize action.");
    }
    private sealed record WindowHandle(nint HandleValue) : INativeWindowHandle
    { public nint Handle => HandleValue; public string Platform => "windows"; }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    { public nint Window; public uint Id; public nuint WParam; public nint LParam; public uint Time; public int X; public int Y; public uint Private; }
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateWindowExW(uint ex, string @class, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32")] private static partial nint GetMenu(nint window);
    [LibraryImport("user32")] private static partial nint GetSubMenu(nint menu, int position);
    [LibraryImport("user32")] private static partial uint GetMenuItemID(nint menu, int position);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PostMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool PeekMessageW(out Message message, nint window, uint minimum, uint maximum, uint flags);
    [LibraryImport("user32")] private static partial nint DispatchMessageW(in Message message);
    [LibraryImport("user32")] private static partial int ShowWindow(nint window, int command);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindowVisible(nint window);
}
