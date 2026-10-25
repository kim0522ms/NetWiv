using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static class MenuReclamationTests
{
    internal static void Run(TestDispatcher dispatcher)
    {
        var driver = new PopupDriver();
        using var menus = new DesktopMenus(dispatcher, driver);
        var consumedRoot = menus.CreateMenu();
        var consumedItem = menus.CreateItem(new() { Text = "Consumed status release" }); consumedRoot.SetItems(consumedItem);
        IDisposable? consumedReference = menus.Retain(consumedRoot);
        var nativeReleases = 0;
        Check.Throws<InvalidOperationException>(() => MacTrayEvents.ReleaseConsumedStatus(ref consumedReference, () => { nativeReleases++; return 0; }));
        Check.That(nativeReleases == 1 && consumedReference is null && menus.TryReleaseDetached(consumedRoot, consumedItem),
            "A consumed native status cleanup failure must report its error while releasing the logical tray pin without retry.");
        var root = menus.CreateMenu();
        var alternate = menus.CreateMenu();
        var shared = menus.CreateSubmenu("Shared");
        var item = menus.CreateItem(new() { Text = "Shared item" });
        shared.SetItems(item); root.SetItems(shared); alternate.SetItems(shared);
        Check.Throws<InvalidOperationException>(() => menus.TryReleaseDetached(root, shared, item));
        Check.That(root.Items.Single() == shared && item.State.Text == "Shared item", "Failed alias preflight must leave the complete graph usable.");
        using (menus.Attach(root, new TestWindow(1)))
            Check.Throws<InvalidOperationException>(() => menus.TryReleaseDetached(root));
        alternate.SetItems();
        using (menus.Retain(root))
            Check.Throws<InvalidOperationException>(() => menus.TryReleaseDetached(root, shared, item));

        menus.Popup(root, new TestWindow(1));
        root.SetItems(); // The native popup still owns the old snapshot's nodes.
        Check.That(!menus.TryReleaseDetached(shared, item), "A popup snapshot must retain nodes removed from the current graph.");
        Check.Throws<InvalidOperationException>(() => menus.ReleaseDetached(shared, item));
        driver.Close(); driver.Close();
        Check.That(menus.NativeReferenceCount == 0, "Popup completion must release its snapshot exactly once.");
        var delivered = 0;
        menus.Activated += _ => delivered++;
        driver.Activate!(item.Id);
        menus.ReleaseDetached(root, alternate, shared, item);
        dispatcher.Drain();
        Check.That(delivered == 0 && menus.RetainedNodeCount == 0, "Releasing a detached graph must reclaim nodes and reject already queued activation.");
        Check.Throws<ObjectDisposedException>(() => item.Update(new() { Text = "Released" }));
        Check.Throws<ObjectDisposedException>(() => _ = root.Items);
        Check.Throws<ObjectDisposedException>(() => _ = item.State);
        Check.Throws<ObjectDisposedException>(() => menus.CreateMenu().SetItems(item));

        for (var index = 0; index < 1024; index++)
        {
            var replacement = menus.CreateMenu();
            var child = menus.CreateItem(new() { Text = "Replacement", Icon = new PixelBuffer(1, 1, [1, 2, 3, 4]) });
            replacement.SetItems(child);
            menus.ReleaseDetached(replacement, child);
        }
        Check.That(menus.RetainedNodeCount == 0, "Repeated full replacements must not retain old menu nodes or their images.");
        var failed = menus.CreateMenu(); var failedItem = menus.CreateItem(new() { Text = "Failed popup" }); failed.SetItems(failedItem);
        driver.Fail = true;
        Check.Throws<IOException>(() => menus.Popup(failed, new TestWindow(1)));
        Check.That(menus.TryReleaseDetached(failed, failedItem), "A popup admission failure must release its provisional reference.");

        var closing = menus.CreateMenu(); var closingItem = menus.CreateItem(new() { Text = "Owner stop" }); closing.SetItems(closingItem);
        driver.Fail = false;
        menus.Popup(closing, new TestWindow(1));
        menus.Dispose();
        Check.That(driver.Closed == 2 && menus.NativeReferenceCount == 0, "Owner disposal must close a pending popup and release its snapshot.");
    }

    private sealed class PopupDriver : IMenuDriver, IMenuPopupDriver
    {
        public Action<long>? Activate { get; set; }
        public Action<nint>? WindowDestroyed { get; set; }
        private Action? completed;
        internal bool Fail;
        internal int Closed;
        public void Replace(IReadOnlyList<MenuAttachmentSnapshot> desired) { }
        public void ShowPopup(MenuSnapshot menu, INativeWindowHandle parent, PhysicalPoint? position, Action closed)
        {
            if (Fail) throw new IOException("Synthetic popup preparation failure.");
            completed = closed;
        }
        internal void Close() { var action = completed; completed = null; if (action is not null) { Closed++; action(); } }
        public void Dispose() => Close();
    }
}
