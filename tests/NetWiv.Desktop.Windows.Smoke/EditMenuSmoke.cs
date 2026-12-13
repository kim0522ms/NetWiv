using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;
using NetWiv.Desktop.Services;
using NetWiv.Desktop.Windows;

internal static partial class EditMenuSmoke
{
    internal static void Run()
    {
        using var app = DesktopApplication.CreateBuilder(new WindowsDesktopBackend()).Build();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        app.Run(async session =>
        {
            var assets = AssetBundle.FromFiles([new("index.html", "<!doctype html><title>edit</title><input value=hello>"u8.ToArray())]);
            var window = await session.CreateWindowAsync(new(), new() { ResourceHandler = assets.HandleAsync });
            var view = window.WebView;
            await ScriptEvaluationSmoke.Ready(view, "edit", timeout.Token);
            var services = await session.Dispatcher.InvokeAsync(() => new WindowsDesktopServices(session.Dispatcher));
            try
            {
                await ApplicationMenuAsync(session, window, services);
                await window.SetBadgeAsync("99+");
                await window.SetBadgeAsync(null);
                await window.FocusAsync();
                await view.FocusAsync();
                await view.EvaluateScriptAsync("(()=>{const i=document.querySelector('input');i.focus();i.setSelectionRange(0,0)})()", timeout.Token);
                var actions = new[] { MenuAction.SelectAll, MenuAction.Copy, MenuAction.Cut, MenuAction.Paste, MenuAction.Undo, MenuAction.Redo };
                await session.Dispatcher.InvokeAsync(() =>
                {
                    var menu = services.Menus.CreateMenu();
                    menu.SetItems(actions.Select(action => services.Menus.CreateItem(new() { Text = action.ToString(), Action = action })).ToArray());
                    services.Menus.Attach(menu, (INativeWindowHandle)window.Host);
                    return true;
                });
                foreach (var action in actions)
                {
                    await session.Dispatcher.InvokeAsync(() =>
                    {
                        var handle = ((INativeWindowHandle)window.Host).Handle;
                        SendMessageW(handle, 0x111, GetMenuItemID(GetMenu(handle), Array.IndexOf(actions, action)), 0);
                        return true;
                    });
                    var expression = action switch
                    {
                        MenuAction.SelectAll => "document.activeElement.selectionEnd===5",
                        MenuAction.Cut or MenuAction.Undo => "document.activeElement.value===''",
                        _ => "document.activeElement.value==='hello'"
                    };
                    for (int i = 0; !(await view.EvaluateScriptAsync(expression, timeout.Token)).GetBoolean(); i++)
                    {
                        if (i == 100) throw new InvalidOperationException($"The focused input did not receive {action}.");
                        await Task.Delay(20);
                    }
                }
                Console.WriteLine("PASS: Windows edit menu selection, cut, paste, undo and redo in a focused WebView2 input");
            }
            finally { await services.DisposeAsync(); await window.CloseAsync(); }
        });
    }

    private static async Task ApplicationMenuAsync(DesktopSession session, DesktopWindow first, WindowsDesktopServices services)
    {
        var handle = ((INativeWindowHandle)first.Host).Handle;
        var menus = services.Menus;
        var fallback = await session.Dispatcher.InvokeAsync(() =>
        {
            foreach (var action in new[] { MenuAction.HideOthers, MenuAction.ShowAll, MenuAction.Services })
            {
                if (menus.SupportedActions.Contains(action)) throw new InvalidOperationException($"Windows advertised {action}.");
                try { menus.CreateItem(new() { Text = action.ToString(), Action = action }); }
                catch (NotSupportedException) { continue; }
                throw new InvalidOperationException($"Windows accepted {action}.");
            }
            if (!menus.SupportsApplicationMenu) throw new InvalidOperationException("Windows dispatcher did not advertise application menus.");
            var menu = menus.CreateMenu();
            menu.SetItems(menus.CreateItem(new() { Text = "Fullscreen", Action = MenuAction.Fullscreen }),
                menus.CreateItem(new() { Text = "Bring all", Action = MenuAction.BringAllToFront }));
            var lease = menus.AttachApplication(menu);
            if (GetMenu(handle) == 0) throw new InvalidOperationException("Existing window did not inherit the application menu.");
            return lease;
        });
        var second = await session.CreateWindowAsync(new() { Id = "menu-sibling", Visible = false }, new() { Source = new Uri("about:blank") });
        await session.Dispatcher.InvokeAsync(() =>
        {
            var sibling = ((INativeWindowHandle)second.Host).Handle;
            if (GetMenu(sibling) == 0) throw new InvalidOperationException("New window did not inherit the application menu.");
            var shared = GetMenuItemID(GetMenu(sibling), 0);
            var menu = menus.CreateMenu();
            menu.SetItems(menus.CreateItem(new() { Text = "Override" }));
            using (menus.Attach(menu, (INativeWindowHandle)first.Host))
            {
                if (GetMenuItemID(GetMenu(handle), 0) == shared || GetMenuItemID(GetMenu(sibling), 0) != shared)
                    throw new InvalidOperationException("Window override replaced a sibling's application menu.");
            }
            if (GetMenuItemID(GetMenu(handle), 0) != shared) throw new InvalidOperationException("Detaching override did not restore the default.");
            return true;
        });
        await session.Dispatcher.InvokeAsync(() => SendMessageW(handle, 0x111, GetMenuItemID(GetMenu(handle), 1), 0));
        if ((await second.GetSnapshotAsync()).Visible) throw new InvalidOperationException("BringAllToFront revealed a hidden window.");
        await second.SetVisibleAsync(true);
        await session.Dispatcher.InvokeAsync(() =>
        {
            var sibling = ((INativeWindowHandle)second.Host).Handle;
            foreach (var source in new[] { sibling, handle })
            {
                SendMessageW(source, 0x111, GetMenuItemID(GetMenu(source), 1), 0);
                var other = source == sibling ? handle : sibling;
                var next = source;
                for (var i = 0; i < 256 && next != 0 && next != other; i++) next = SmokeNative.GetWindow(next, 2);
                if (next != other) throw new InvalidOperationException("BringAllToFront did not raise the invoking window last.");
            }
            return true;
        });
        await second.CloseAsync();
        foreach (var fullscreen in new[] { true, false })
        {
            await session.Dispatcher.InvokeAsync(() => SendMessageW(handle, 0x111, GetMenuItemID(GetMenu(handle), 0), 0));
            if (((await first.GetSnapshotAsync()).State == WindowState.Fullscreen) != fullscreen)
                throw new InvalidOperationException("The inherited fullscreen role failed.");
        }
        await session.Dispatcher.InvokeAsync(() =>
        {
            fallback.Dispose();
            if (GetMenu(handle) != 0) throw new InvalidOperationException("Application menu remained after detachment.");
            return true;
        });
        Console.WriteLine("PASS Windows application menu inheritance, sibling override, BringAllToFront, fullscreen and detach");
    }

    [LibraryImport("user32")] private static partial nint GetMenu(nint window);
    [LibraryImport("user32")] private static partial uint GetMenuItemID(nint menu, int position);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nuint command, nint data);
}
