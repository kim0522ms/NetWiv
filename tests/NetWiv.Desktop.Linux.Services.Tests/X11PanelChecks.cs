using System.Runtime.ExceptionServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;
using NetWiv.Desktop.Services;

internal static class X11PanelChecks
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
                    var item = services.Menus.CreateItem(new() { Text = "Synthetic XEmbed action" });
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
        Console.WriteLine("PASS GTK tray menu replacement, XEmbed icon geometry, primary click, popup selection and disposal");
    }
}
