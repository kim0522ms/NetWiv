using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class MacAboutMenuTests
{
    internal static void Run()
    {
        if ((int)MenuAction.Fullscreen != 16 || (int)MenuAction.Services != 17 || (int)MenuAction.BringAllToFront != 18)
            throw new Exception("The appended Mac menu role identities changed.");
        var metadata = new AboutMetadata { Comments = "<b>literal</b>", Authors = ["Synthetic author"], Copyright = "Synthetic copyright",
            License = "Synthetic license", Credits = "Synthetic credits", WebsiteLabel = "Synthetic label" };
        var text = MacMenuDriver.AboutCredits(metadata)!;
        foreach (var value in new[] { "<b>literal</b>", "Synthetic author", "Synthetic copyright", "Synthetic license", "Synthetic credits", "Synthetic label" })
            if (!text.Contains(value, StringComparison.Ordinal)) throw new Exception("The Mac About projection omitted adopted text.");
        if (MacMenuDriver.AboutCredits(new()) is not null) throw new Exception("Empty About metadata replaced bundle credits.");
        var service = new MenuEntry(1, new() { Text = "Services", Action = MenuAction.Services }, false, false, []);
        MacMenuDriver.ValidateServices([service], allowServices: true);
        try { MacMenuDriver.ValidateServices([service], allowServices: false); throw new Exception("A popup accepted the main-menu Services role."); }
        catch (NotSupportedException) { }
        try { MacMenuDriver.ValidateServices([service, service], allowServices: true); throw new Exception("Two Services submenus claimed the single AppKit slot."); }
        catch (InvalidOperationException) { }
        Console.WriteLine("PASS: Mac About plain-text projection and Services placement/uniqueness admission");
    }

    internal static void RunNative(IUiDispatcher dispatcher)
    {
        using var driver = new MacMenuDriver(dispatcher);
        using var menus = new DesktopMenus(dispatcher, driver);
        driver.RetainAbout = menus.RetainAbout;
        var root = menus.CreateMenu();
        var oldIcon = new PixelBuffer(1, 1, [255, 0, 0, 255]);
        var nextIcon = new PixelBuffer(1, 1, [0, 255, 0, 255]);
        var item = menus.CreateItem(new() { Text = "About synthetic", Action = MenuAction.About,
            About = new() { Name = "Synthetic About", Version = "7", ShortVersion = "1", Authors = ["Synthetic author"],
                Comments = "Literal <b>text</b>", Copyright = "Synthetic copyright", License = "Synthetic license",
                Credits = "Synthetic credits", Website = "https://example.invalid/", WebsiteLabel = "Synthetic website", Icon = oldIcon } });
        root.SetItems(item);
        var snapshot = menus.Build(root);
        using (var native = driver.Build(snapshot))
        {
            Send(native.Items[0], Selector("clicked:"), 0);
            if (!menus.GetRetainedImages(root).Contains(oldIcon)) throw new Exception("The actual About panel failed to pin its old image.");
            item.Update(item.State with { About = item.State.About! with { Icon = nextIcon } });
            if (!menus.GetRetainedImages(root).Contains(oldIcon) || menus.GetRetainedImages(root).Contains(nextIcon))
                throw new Exception("Metadata replacement changed the image charged to the open About panel.");
            if (menus.TryReleaseDetached(root, item)) throw new Exception("An open About panel released its logical source.");
            driver.CloseAbout();
            if (menus.GetRetainedImages(root).Count != 0) throw new Exception("Closing the exact About panel retained its image charge.");
        }
        using (var native = driver.Build(menus.Build(root)))
        {
            Send(native.Items[0], Selector("clicked:"), 0);
            if (!menus.GetRetainedImages(root).Contains(nextIcon)) throw new Exception("A new About panel did not capture the replacement metadata.");
            driver.Dispose();
            if (menus.GetRetainedImages(root).Count != 0) throw new Exception("Service disposal did not close its About panel and release its exact pin.");
        }
        Console.WriteLine("PASS: actual owned AppKit About panel old-icon retention, metadata replacement, close and service disposal");
    }

    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Selector(string value);
    [LibraryImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static partial void Send(nint receiver, nint selector, nint argument);
}
