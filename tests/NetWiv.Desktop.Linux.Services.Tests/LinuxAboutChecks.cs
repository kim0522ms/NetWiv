using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class LinuxAboutChecks
{
    internal static async Task VerifyAsync(DesktopSession session, LinuxDesktopServices services, Action<bool, string> check)
    {
        var parent = await session.CreateWindowAsync(new() { Id = "about-owner", Width = 240, Height = 140 }, new WebViewOptions { Source = new Uri("about:blank") });
        MenuRoot? root = null;
        MenuNode? item = null;
        var icon = new PixelBuffer(1, 1, new byte[] { 7, 11, 13, 255 });
        var program = "NetWiv owned synthetic " + Guid.NewGuid().ToString("N");
        await session.Dispatcher.InvokeAsync(() =>
        {
            root = services.Menus.CreateMenu();
            item = services.Menus.CreateItem(new() { Text = "About", Action = MenuAction.About, Enabled = false,
                About = new AboutMetadata { Name = program, Version = "2", ShortVersion = "1", Authors = ["Synthetic author"], Comments = "Literal <b>comment</b>",
                    Copyright = "Synthetic copyright", License = "Synthetic license", Website = "https://example.invalid/", WebsiteLabel = "Synthetic website", Credits = "Literal <b>credits</b>", Icon = icon } });
            root.SetItems(item);
            var attachment = services.Menus.Attach(root, (INativeWindowHandle)parent.Host);
            gtk_menu_item_activate(Item(((INativeWindowHandle)parent.Host).Handle));
            check(Find(program) == 0, "disabled GTK About command does not open a native panel");
            item.Update(item.State with { Enabled = true });
            gtk_menu_item_activate(Item(((INativeWindowHandle)parent.Host).Handle));
            var dialog = Find(program);
            check(dialog != 0 && Text(gtk_about_dialog_get_version(dialog)) == "2 (1)"
                && Text(gtk_about_dialog_get_comments(dialog)) == "Literal <b>comment</b>" && Text(Marshal.ReadIntPtr(gtk_about_dialog_get_authors(dialog))) == "Synthetic author",
                "actual GtkAboutDialog projects typed metadata and preserves plain text");
            var logo = gtk_about_dialog_get_logo(dialog);
            var pixels = new byte[4]; Marshal.Copy(gdk_pixbuf_get_pixels(logo), pixels, 0, pixels.Length);
            check(pixels.SequenceEqual(icon.Pixels.ToArray()), "actual GtkAboutDialog owns the requested synthetic icon pixels");
            item.Update(item.State with { About = item.State.About! with { Name = "Replacement", Icon = new PixelBuffer(1, 1, new byte[] { 17, 19, 23, 255 }) } });
            attachment.Dispose(); root.SetItems();
            check(services.Menus.GetRetainedImages(root).Single() == icon && !services.Menus.TryReleaseDetached(item),
                "open GTK About charges original snapshot pixels and pins the retired node after replacement");
            return true;
        });
        await parent.CloseAsync();
        await session.Dispatcher.InvokeAsync(() =>
        {
            check(Find(program) == 0 && services.Menus.GetRetainedImages(root!).Count == 0 && services.Menus.TryReleaseDetached(root!, item!),
                "GTK About parent destruction releases native panel and exact retired pixels");
            return true;
        });
        var stopParent = await session.CreateWindowAsync(new() { Id = "about-stop-owner", Width = 240, Height = 140 }, new WebViewOptions { Source = new Uri("about:blank") });
        await session.Dispatcher.InvokeAsync(() =>
        {
            var local = new LinuxDesktopServices(session.Dispatcher);
            var menu = local.Menus.CreateMenu(); menu.SetItems(local.Menus.CreateItem(new() { Text = "About", Action = MenuAction.About, About = new() { Name = program, Icon = icon } }));
            using var attachment = local.Menus.Attach(menu, (INativeWindowHandle)stopParent.Host);
            gtk_menu_item_activate(Item(((INativeWindowHandle)stopParent.Host).Handle));
            check(Find(program) != 0, "GTK About opens before service shutdown");
            local.Dispose();
            check(Find(program) == 0, "GTK service shutdown closes its owned About panel");
            return true;
        });
        await stopParent.CloseAsync();
    }
    private static nint Item(nint window) => Child(Child(gtk_bin_get_child(window), 0), 0);
    private static nint Child(nint container, int index)
    {
        var list = gtk_container_get_children(container);
        try { var item = list; for (var i = 0; i < index; i++) item = Marshal.ReadIntPtr(item, IntPtr.Size); return Marshal.ReadIntPtr(item); }
        finally { g_list_free(list); }
    }
    private static nint Find(string program)
    {
        var list = gtk_window_list_toplevels();
        try
        {
            // GTK localizes the title when setting the program name.
            for (var entry = list; entry != 0; entry = Marshal.ReadIntPtr(entry, IntPtr.Size))
            {
                var window = Marshal.ReadIntPtr(entry);
                if (TestNative.g_type_check_instance_is_a(window, gtk_about_dialog_get_type()) != 0
                    && Text(gtk_about_dialog_get_program_name(window)) == program) return window;
            }
        }
        finally { g_list_free(list); }
        return 0;
    }
    private static string? Text(nint value) => Marshal.PtrToStringUTF8(value);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_list_toplevels();
    [LibraryImport("libgtk-3.so.0")] private static partial nuint gtk_about_dialog_get_type();
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_bin_get_child(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_container_get_children(nint container);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_menu_item_activate(nint item);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_about_dialog_get_program_name(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_about_dialog_get_version(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_about_dialog_get_comments(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_about_dialog_get_authors(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_about_dialog_get_logo(nint window);
    [LibraryImport("libgdk_pixbuf-2.0.so.0")] private static partial nint gdk_pixbuf_get_pixels(nint pixbuf);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
}
