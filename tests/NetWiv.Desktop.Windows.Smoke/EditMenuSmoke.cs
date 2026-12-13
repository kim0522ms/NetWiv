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

    [LibraryImport("user32")] private static partial nint GetMenu(nint window);
    [LibraryImport("user32")] private static partial uint GetMenuItemID(nint menu, int position);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nuint command, nint data);
}
