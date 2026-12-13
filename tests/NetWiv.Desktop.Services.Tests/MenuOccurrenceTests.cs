using NetWiv.Desktop.Services;

internal static class MenuOccurrenceTests
{
    internal static void Run(TestDispatcher dispatcher)
    {
        var driver = new TestDriver();
        using var menus = new DesktopMenus(dispatcher, driver);
        var root = menus.CreateMenu(); var ancestor = menus.CreateSubmenu("Occurrence parent");
        var item = menus.CreateItem(new() { Text = "Occurrence command", CheckOnActivate = true });
        ancestor.SetItems(item); root.SetItems(ancestor);
        using var first = menus.Attach(root, new TestWindow(1));
        using var second = menus.Attach(root, new TestWindow(2));
        var calls = 0;
        menus.Activated += node =>
        {
            calls++;
            Check.That(driver.Current.All(a => a.Menu.Items[0].Children[0].Options.Checked == node.State.Checked),
                "All native copies must agree before application callbacks.");
        };
        bool CurrentPath() => root.Items.Contains(ancestor) && ancestor.State.Enabled && ancestor.Items.Contains(item);

        menus.ActivateOccurrence(item.Id, CurrentPath);
        Check.That(calls == 0, "Scoped activation must not run application code inline.");
        ancestor.Update(ancestor.State with { Enabled = false });
        dispatcher.Drain();
        Check.That(calls == 0, "Disabling an occurrence ancestor before queued delivery must suppress its event.");

        ancestor.Update(ancestor.State with { Enabled = true });
        menus.ActivateOccurrence(item.Id, CurrentPath);
        root.SetItems(item); // The same logical ID remains enabled through a different path.
        dispatcher.Drain();
        Check.That(calls == 0, "An enabled alias cannot authorize a removed occurrence's queued event.");

        root.SetItems(ancestor, item);
        menus.ActivateOccurrence(item.Id, CurrentPath);
        dispatcher.Drain();
        Check.That(calls == 1 && item.State.Checked, "A current occurrence must toggle once.");
        menus.ActivateOccurrence(item.Id, CurrentPath);
        dispatcher.Drain();
        Check.That(calls == 2 && !item.State.Checked, "The second activation must clear the check.");
        var failed = false;
        menus.ActionFailed += error => failed = error is IOException;
        driver.FailNext = true;
        menus.ActivateOccurrence(item.Id, CurrentPath);
        dispatcher.Drain();
        Check.That(failed && !item.State.Checked && calls == 2, "A failed toggle must preserve state and suppress callbacks.");
        menus.ActivateOccurrence(item.Id, CurrentPath);
        item.Update(item.State with { Enabled = false });
        dispatcher.Drain();
        Check.That(!item.State.Checked && calls == 2, "Disabled queued toggles must be ignored.");
        item.Update(item.State with { Enabled = true });
        menus.ActivateOccurrence(item.Id, CurrentPath);
        menus.Dispose();
        dispatcher.Drain();
        Check.That(calls == 2, "Owner disposal must suppress queued scoped delivery before evaluating released graph state.");
    }
}
