using System.Runtime.ExceptionServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;
using NetWiv.Desktop.Services;

internal static class LinuxInteractionChecks
{
    internal static Task RunAsync(bool restartWatcher, bool trayOnly)
    {
        if (Environment.GetEnvironmentVariable("NETWIV_TEST_INTERACTION_SESSION") is null || Environment.GetEnvironmentVariable("NETWIV_TEST_PRIVATE_DBUS_CHILD") is not null)
            throw new InvalidOperationException("Use run-linux-services-interaction.sh without the synthetic protocol bus fixture.");
        var backend = new LinuxDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend); builder.ExitOnLastWindowClose = false;
        using var app = builder.Build();
        Exception? failure = null;
        var checks = 0;
        void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); checks++; Console.WriteLine("PASS: " + message); }
        app.Run(async session =>
        {
            OwnedInteractionPanel? panel = null;
            LinuxDesktopServices? services = null;
            IDesktopTrayIcon? tray = null;
            try
            {
                panel = await OwnedInteractionPanel.StartAsync();
                services = await session.Dispatcher.InvokeAsync(() => new LinuxDesktopServices(session.Dispatcher));
                if (!trayOnly)
                {
                    var window = await session.CreateWindowAsync(new() { Id = "owned-interaction", Title = "Synthetic XTest input", Width = 400, Height = 240 }, new WebViewOptions { Source = new Uri("about:blank") });
                    await VerifyWindowInput(session, services, window, Check);
                    await window.CloseAsync();
                }
                var root = await session.Dispatcher.InvokeAsync(() => services.Menus.CreateMenu());
                var selected = NewSignal();
                MenuNode? active = null;
                await session.Dispatcher.InvokeAsync(() =>
                {
                    var disabled = services.Menus.CreateItem(new() { Text = "Disabled synthetic row", Enabled = false });
                    active = services.Menus.CreateItem(new() { Text = "Current synthetic row", Checked = true });
                    root.SetItems(disabled, active);
                    services.Menus.Activated += node => { if (ReferenceEquals(node, active)) selected.TrySetResult(); };
                    tray = services.CreateTrayIcon(new() { Icon = new PixelBuffer(2, 1, new byte[] { 255, 0, 0, 255, 0, 255, 0, 255 }), Menu = root });
                    return true;
                });
                await Eventually(async () => (await InteractionBus.Items()).Length == 1, "actual AppIndicator watcher registration");
                var item = (await InteractionBus.Items()).Single();
                Check((await InteractionBus.ItemProperty(item, "Id")).StartsWith("netwiv-", StringComparison.Ordinal), "owned watcher registers the real NetWiv AppIndicator item");
                var menu = await InteractionBus.ItemProperty(item, "Menu");
                var layout = await InteractionBus.Layout(item, menu);
                Check(!layout.Find("Disabled synthetic row").Enabled && layout.Find("Current synthetic row").Toggle == 1,
                    "actual dbusmenu exports current disabled and checked row state");
                Check(layout.Find("Current synthetic row").Visible, "the actual exported tray menu row is visible to its native host");
                var initialPoint = await InteractionInput.PanelPoint(panel.ProcessId);
                InteractionInput.Click(initialPoint.X, initialPoint.Y);
                await InteractionInput.WaitForPopup();
                InteractionInput.Keys(0xff50); InteractionInput.Keys(0xff0d);
                await selected.Task.WaitAsync(TimeSpan.FromSeconds(15));
                await InteractionInput.WaitForPopup(false);
                Check(true, "XTest owned-panel context menu selects its current enabled tray row");
                selected = NewSignal();
                if (restartWatcher)
                {
                    var oldOwner = await InteractionBus.WatcherOwner();
                    await panel.RestartAsync();
                    await Eventually(async () => (await InteractionBus.Items()).Contains(item), "automatic Ayatana registration after owned panel restart");
                    Check(await InteractionBus.WatcherOwner() != oldOwner && await InteractionBus.ItemProperty(item, "Status") == "Active",
                        "Ayatana reconnects the same active item when only the owned watcher/panel restarts");
                    await session.Dispatcher.InvokeAsync(() =>
                    {
                        tray!.SetVisible(false);
                        active!.Update(active.State with { Text = "Updated synthetic row", Checked = true });
                        tray.SetIcon(new PixelBuffer(1, 1, new byte[] { 0, 0, 255, 255 }));
                        return true;
                    });
                    var updatedIcon = await InteractionBus.ItemProperty(item, "IconName");
                    await panel.RestartAsync();
                    await Eventually(async () => (await InteractionBus.Items()).Contains(item), "passive Ayatana registration after owned watcher restart");
                    Check(await InteractionBus.ItemProperty(item, "Status") == "Passive" && await InteractionBus.ItemProperty(item, "IconName") == updatedIcon,
                        "owned watcher recovery preserves desired hidden state and the latest icon");
                    layout = await InteractionBus.Layout(item, menu);
                    Check(layout.Find("Updated synthetic row").Toggle == 1, "owned watcher recovery exposes the latest dbusmenu graph");
                    await session.Dispatcher.InvokeAsync(() => { tray!.SetVisible(true); return true; });
                    await Eventually(async () => await InteractionBus.ItemProperty(item, "Status") == "Active", "windowless active tray state");
                    // This dedicated panel contains only the fixture's one systray plugin/item.
                    // Successful input is established by the actual remote dbusmenu callback,
                    // not by a direct FilterMessage call or an AppIndicator click event.
                    var point = await InteractionInput.PanelPoint(panel.ProcessId);
                    InteractionInput.Click(point.X, point.Y);
                    await InteractionInput.WaitForPopup();
                    InteractionInput.Keys(0xff50); InteractionInput.Keys(0xff0d); // Home, Return; skip disabled row.
                    await selected.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    await InteractionInput.WaitForPopup(false);
                    Check(true, "XTest panel context selection reaches the current owned tray menu while the app has no window");
                }
                else
                {
                    // Replacing the entire projection must show only its new subtree,
                    // keep failed preparation atomic, and release the retired root pin.
                    MenuRoot? replacement = null;
                    await session.Dispatcher.InvokeAsync(() =>
                    {
                        replacement = services.Menus.CreateMenu();
                        var disabled = services.Menus.CreateItem(new() { Text = "Replacement disabled", Enabled = false });
                        active = services.Menus.CreateItem(new() { Text = "Replacement current" });
                        replacement.SetItems(disabled, active);
                        tray!.Update("", replacement);
                        services.Menus.ReleaseDetached(root, root.Items[0], root.Items[1]);
                        return true;
                    });
                    await Select("Replacement current");
                    await session.Dispatcher.InvokeAsync(() =>
                    {
                        var bad = services.Menus.CreateMenu();
                        var control = services.Menus.CreateItem(new() { Text = "Control conflict", Shortcut = new(ShortcutKey.K, ShortcutModifiers.Control) });
                        var primary = services.Menus.CreateItem(new() { Text = "Primary conflict", Shortcut = new(ShortcutKey.K, ShortcutModifiers.Primary) });
                        bad.SetItems(control, primary);
                        var references = services.Menus.NativeReferenceCount;
                        try { tray!.Update("", bad); throw new InvalidOperationException("A conflicting native tray graph was accepted."); }
                        catch (InvalidOperationException error) when (!error.Message.StartsWith("A conflicting", StringComparison.Ordinal)) { }
                        Check(services.Menus.NativeReferenceCount == references, "failed native tray preparation preserves its existing root pin");
                        services.Menus.ReleaseDetached(bad, control, primary);
                        return true;
                    });
                    await Select("Replacement current");
                    var mutated = false;
                    await session.Dispatcher.InvokeAsync(() =>
                    {
                        services.Menus.Activated += node =>
                        {
                            if (ReferenceEquals(node, active) && !mutated)
                            {
                                mutated = true;
                                active.Update(active.State with { Text = "Mutated by native activation", Checked = true });
                            }
                        };
                        return true;
                    });
                    await Select("Replacement current");
                    await Select("Mutated by native activation");
                    Check(mutated, "native tray activation safely commits a new visible graph during its application callback");

                    async Task Select(string text)
                    {
                        selected = NewSignal();
                        var currentMenu = await InteractionBus.ItemProperty(item, "Menu");
                        var current = await InteractionBus.Layout(item, currentMenu);
                        Check(current.Find(text).Visible && current.Find(text).Enabled, "actual dbusmenu exposes its current visible enabled row");
                        // The exact owned panel/item stays in this fixed slot until
                        // restart; menu replacements preserve that owned host slot.
                        InteractionInput.Click(initialPoint.X, initialPoint.Y);
                        await InteractionInput.WaitForPopup();
                        InteractionInput.Keys(0xff50); InteractionInput.Keys(0xff0d);
                        await selected.Task.WaitAsync(TimeSpan.FromSeconds(15));
                        await InteractionInput.WaitForPopup(false);
                        Check(true, "actual XTest selection reaches the latest owned tray projection");
                    }
                }
                await session.Dispatcher.InvokeAsync(() => { tray!.Dispose(); tray = null; return true; });
                await Eventually(async () => (await InteractionBus.Items()).Length == 0, "owned tray unregister on dispose");
                Check(true, "actual watcher removes the disposed owned tray item");
            }
            catch (Exception error) { failure = error; }
            finally
            {
                try { if (services is not null) await services.DisposeAsync(); }
                finally { try { if (panel is not null) await panel.DisposeAsync(); } finally { await session.StopAsync(); } }
            }
        });
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        Check(backend.IsNativeStateReleased && LinuxWindow.CallbackRootCount == 0, "owned interaction fixture releases native backend state");
        Console.WriteLine($"PASS {checks}: owned X11 actual AppIndicator/dbusmenu input" + (restartWatcher ? " and watcher recovery" : " and menu replacement") + " (no physical desktop acceptance)");
        return Task.CompletedTask;
    }

    private static async Task VerifyWindowInput(DesktopSession session, LinuxDesktopServices services, DesktopWindow window, Action<bool, string> check)
    {
        var calls = 0;
        using var sentinel = new SemaphoreSlim(0);
        MenuNode? command = null;
        MenuNode? ancestor = null;
        MenuRoot? root = null;
        MenuAttachment? attachment = null;
        await session.Dispatcher.InvokeAsync(() =>
        {
            root = services.Menus.CreateMenu(); ancestor = services.Menus.CreateSubmenu("Synthetic tools");
            command = services.Menus.CreateItem(new() { Text = "Synthetic accelerator", Shortcut = new(ShortcutKey.K, ShortcutModifiers.Control | ShortcutModifiers.Shift) });
            var marker = services.Menus.CreateItem(new() { Text = "Native input barrier", Shortcut = new(ShortcutKey.F8, ShortcutModifiers.None) });
            ancestor.SetItems(command); root.SetItems(ancestor, marker);
            services.Menus.Activated += node => { if (ReferenceEquals(node, command)) Interlocked.Increment(ref calls); if (ReferenceEquals(node, marker)) sentinel.Release(); };
            attachment = services.Menus.Attach(root, (INativeWindowHandle)window.Host);
            return true;
        });
        await window.FocusAsync(); await Eventually(async () => (await window.GetSnapshotAsync()).Focused, "GTK input focus");
        async Task SendChord()
        {
            // Keep the key sequence in GTK. WebKit may asynchronously forward
            // unhandled keys after the next menu projection has been installed.
            await session.Dispatcher.InvokeAsync(() =>
            {
                InteractionInput.SetWindowFocus(((INativeWindowHandle)window.Host).Handle, 0);
                return true;
            });
            InteractionInput.Keys(0xffe3, 0xffe1, 0x006b);
        }
        async Task Input()
        {
            await SendChord();
            InteractionInput.Keys(0xffc5); // F8, a real native accelerator barrier after the tested chord.
            if (!await sentinel.WaitAsync(TimeSpan.FromSeconds(5))) throw new TimeoutException("The native input barrier did not activate.");
        }
        await Input();
        await Eventually(() => Task.FromResult(Volatile.Read(ref calls) >= 1), "initial accelerator callback");
        check(calls == 1, "XTest keyboard input reaches a real GTK menu accelerator");
        await session.Dispatcher.InvokeAsync(() =>
        {
            ancestor!.Update(ancestor.State with { Enabled = false });
            command!.Update(command.State with { Action = MenuAction.Hide });
            return true;
        });
        await Input(); check(calls == 1, "XTest keyboard input cannot activate an item below a disabled ancestor");
        check((await window.GetSnapshotAsync()).Visible, "XTest disabled-ancestor input cannot execute native GTK Hide");
        await session.Dispatcher.InvokeAsync(() =>
        {
            command!.Update(command.State with { Action = MenuAction.None });
            root!.SetItems(ancestor!, command!, root.Items[1]); return true;
        });
        await Input();
        await Eventually(() => Task.FromResult(Volatile.Read(ref calls) >= 2), "enabled alias callback");
        check(calls == 2, "XTest keyboard input admits the enabled alias while the other ancestor remains disabled");
        var sibling = await session.CreateWindowAsync(new() { Id = "hide-sibling", Title = "Synthetic visible sibling", Width = 220, Height = 140 }, new WebViewOptions { Source = new Uri("about:blank") });
        await session.Dispatcher.InvokeAsync(() => { command!.Update(command.State with { Action = MenuAction.Hide }); return true; });
        await window.FocusAsync(); await Eventually(async () => (await window.GetSnapshotAsync()).Focused, "GTK input focus");
        await SendChord();
        await Eventually(async () => !(await window.GetSnapshotAsync()).Visible, "actual XTest GTK Hide");
        check((await sibling.GetSnapshotAsync()).Visible, "XTest Hide through the enabled alias hides only its attached window");
        await window.SetVisibleAsync(true); await window.FocusAsync(); await sibling.CloseAsync();
        var selected = NewSignal();
        await session.Dispatcher.InvokeAsync(() =>
        {
            attachment!.Dispose();
            var popup = services.Menus.CreateMenu();
            var disabled = services.Menus.CreateItem(new() { Text = "Disabled popup row", Enabled = false });
            var current = services.Menus.CreateItem(new() { Text = "Current popup row" });
            popup.SetItems(disabled, current);
            services.Menus.Activated += node => { if (ReferenceEquals(node, current)) selected.TrySetResult(); };
            services.Menus.Popup(popup, (INativeWindowHandle)window.Host, new PhysicalPoint(120, 160));
            return true;
        });
        await InteractionInput.WaitForPopup();
        InteractionInput.Keys(0xff50); InteractionInput.Keys(0xff0d);
        await selected.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await InteractionInput.WaitForPopup(false);
        check(true, "XTest keyboard selects an enabled item in the current native GTK popup");
        var pressed = NewSignal(); var released = NewSignal();
        var lease = await session.Dispatcher.InvokeAsync(() =>
        {
            var result = services.RegisterShortcuts(new Shortcut(ShortcutKey.F12, ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Shift)).Single();
            result.Activated += () => pressed.TrySetResult(); result.Released += () => released.TrySetResult(); return result;
        });
        InteractionInput.Keys(0xffe3, 0xffe9, 0xffe1, 0xffc9);
        await Task.WhenAll(pressed.Task, released.Task).WaitAsync(TimeSpan.FromSeconds(5));
        check(true, "XTest global chord delivers actual XCB shortcut press and release");
        await session.Dispatcher.InvokeAsync(() => { lease.Dispose(); return true; });
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static async Task Eventually(Func<Task<bool>> predicate, string operation)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10)) { if (await predicate()) return; await Task.Delay(50); }
        throw new TimeoutException(operation + " did not reach its owned native condition.");
    }
}
