using NetWiv.Desktop.Services;

internal static class MenuOccurrenceTests
{
    internal static void Run(TestDispatcher dispatcher)
    {
        using var menus = new DesktopMenus(dispatcher, new TestDriver());
        var root = menus.CreateMenu(); var ancestor = menus.CreateSubmenu("Occurrence parent");
        var item = menus.CreateItem(new() { Text = "Occurrence command" });
        ancestor.SetItems(item); root.SetItems(ancestor);
        var calls = 0;
        menus.Activated += _ => calls++;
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
        Check.That(calls == 1, "An enabled current occurrence must deliver exactly one event.");
        menus.ActivateOccurrence(item.Id, CurrentPath);
        menus.Dispose();
        dispatcher.Drain();
        Check.That(calls == 1, "Owner disposal must suppress queued scoped delivery before evaluating released graph state.");
    }
}
