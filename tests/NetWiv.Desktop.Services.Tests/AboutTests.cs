using System.Collections;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static class AboutTests
{
    internal static void Run(TestDispatcher dispatcher)
    {
        var authors = new[] { "Synthetic author" };
        var icon = new PixelBuffer(1, 1, new byte[] { 1, 2, 3, 255 });
        var metadata = new AboutMetadata { Name = "Synthetic <b>name</b>", Version = "2", ShortVersion = "1", Authors = authors,
            Comments = "Plain <b>comments</b>", Copyright = "Synthetic copyright", License = "Synthetic license", Credits = "Plain <b>credits</b>",
            Website = "https://example.invalid/", WebsiteLabel = "Synthetic website", Icon = icon };
        authors[0] = "Mutated caller array";
        Check.That(metadata.Authors.Single() == "Synthetic author" && metadata.FullVersion == "2 (1)", "Authors must be copied and native version formatting stable.");
        Check.Throws<NotSupportedException>(() => ((IList<string>)metadata.Authors)[0] = "Mutated returned list");
        Check.Throws<ArgumentException>(() => new AboutMetadata { Authors = new OversizedAuthors() });
        Check.Throws<ArgumentException>(() => new AboutMetadata { Authors = [new string('x', 257)] });
        Check.Throws<ArgumentException>(() => (metadata with { Name = new string('x', 257) }).Validate());
        Check.Throws<ArgumentException>(() => (metadata with { Comments = "Invalid\0text" }).Validate());
        Check.Throws<ArgumentException>(() => (metadata with { Website = "file:///synthetic" }).Validate());
        Check.Throws<ArgumentException>(() => (metadata with { Website = "https://user:secret@example.invalid/" }).Validate());
        Check.Throws<ArgumentException>(() => (metadata with { Icon = new PixelBuffer(257, 1, new byte[257 * 4]) }).Validate());
        Check.Throws<ArgumentException>(() => (metadata with { Comments = new string('x', 16384), Credits = new string('x', 16384),
            License = new string('x', 16384), Copyright = new string('x', 16384) }).Validate());
        Check.That(metadata.PlainText().Contains("Plain <b>credits</b>", StringComparison.Ordinal) && metadata.PlainText().Contains("Synthetic author", StringComparison.Ordinal),
            "Windows About content preserves plain text and adopted metadata fields without HTML interpretation.");
        Check.That((int)MenuAction.CloseWindow == 15 && (int)MenuAction.Fullscreen == 16 && (int)MenuAction.Services == 17 && (int)MenuAction.BringAllToFront == 18,
            "Additional roles must not renumber existing native ABI values.");

        var driver = new Driver();
        using var menus = new DesktopMenus(dispatcher, driver);
        Check.Throws<ArgumentException>(() => menus.CreateItem(new() { Text = "Invalid metadata target", About = metadata }));
        var first = menus.CreateMenu(); var second = menus.CreateMenu(); var unrelated = menus.CreateMenu();
        var node = menus.CreateItem(new() { Text = "About", Action = MenuAction.About, About = metadata, Icon = icon });
        first.SetItems(node); second.SetItems(node);
        using var a = menus.Attach(first, new TestWindow(1)); using var b = menus.Attach(second, new TestWindow(2));
        var old = menus.Build(first);
        menus.Popup(first, new TestWindow(1));
        var about = menus.RetainAbout(old, node.Id);
        Check.That(menus.GetRetainedImages(first).Count == 1 && menus.GetRetainedImages(unrelated).Count == 0,
            "Retained popup/About images are identity-deduplicated and strictly root-scoped.");
        var replacement = metadata with { Name = "Replacement", Icon = new PixelBuffer(1, 1, new byte[] { 4, 5, 6, 255 }) };
        node.Update(node.State with { About = replacement, Icon = null });
        Check.That(driver.Current.All(value => ReferenceEquals(value.Menu.Items[0].Options.About, replacement)) && ReferenceEquals(old.Items[0].Options.About, metadata),
            "Alias updates replace every current native projection and leave retained snapshot metadata unchanged.");
        Check.That(menus.GetRetainedImages(first).Single() == icon, "Same-node metadata replacement must keep the retired icon charged until native closure.");
        driver.Fail = true;
        Check.Throws<IOException>(() => node.Update(node.State with { About = metadata }));
        Check.That(ReferenceEquals(node.State.About, replacement), "Failed native preparation must roll back About metadata.");
        a.Dispose(); b.Dispose(); first.SetItems(); second.SetItems();
        Check.That(!menus.TryReleaseDetached(node), "The active About panel must pin its selected node after graph replacement.");
        driver.Close();
        Check.That(menus.GetRetainedImages(first).Single() == icon, "Closing only the popup must retain the still-open About icon.");
        about.Dispose(); about.Dispose();
        Check.That(menus.GetRetainedImages(first).Count == 0 && menus.TryReleaseDetached(first, second, node), "About completion releases exact nodes and retired pixels once.");
        var errors = 0; menus.ActionFailed += _ => errors++;
        menus.ReportActionFailure(new IOException("Synthetic native failure"));
        Check.That(errors == 0, "Native action errors must defer application subscribers."); dispatcher.Drain();
        Check.That(errors == 1, "The asynchronous native action failure must be observable.");
    }
    private sealed class OversizedAuthors : IReadOnlyList<string>
    {
        public int Count => 65;
        public string this[int index] => throw new InvalidOperationException("Oversized input must be rejected before reading/copying elements.");
        public IEnumerator<string> GetEnumerator() => throw new InvalidOperationException("Do not enumerate oversized input.");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
    private sealed class Driver : IMenuDriver, IMenuActionDriver, IMenuPopupDriver
    {
        public Action<long>? Activate { get; set; }
        public Action<nint>? WindowDestroyed { get; set; }
        public IReadOnlySet<MenuAction> SupportedActions { get; } = new HashSet<MenuAction> { MenuAction.None, MenuAction.About };
        internal MenuAttachmentSnapshot[] Current = [];
        internal bool Fail;
        private Action? closed;
        public void Replace(IReadOnlyList<MenuAttachmentSnapshot> values)
        { if (Fail) { Fail = false; throw new IOException("Synthetic About preparation failure"); } Current = values.ToArray(); }
        public void ShowPopup(MenuSnapshot menu, INativeWindowHandle parent, PhysicalPoint? point, Action closed) => this.closed = closed;
        internal void Close() { closed?.Invoke(); closed = null; }
        public void Dispose() => Close();
    }
}
