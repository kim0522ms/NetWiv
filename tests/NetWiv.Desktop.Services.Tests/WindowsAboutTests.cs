using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class WindowsExtendedTests
{
    internal static void RunAbout()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Exception? failure = null;
        var thread = new Thread(() => { try { AboutOnSta(); } catch (Exception error) { failure = error; } }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        Check.That(thread.Join(TimeSpan.FromSeconds(15)), "The owned About scenarios must finish within their deadline.");
        if (failure is not null) throw new InvalidOperationException("Native About scenario failed.", failure);
    }

    private static void AboutOnSta()
    {
        var dispatcher = new ModalDispatcher();
        using var services = new WindowsDesktopServices(dispatcher);
        using var parent = new DialogParent();
        var menu = services.Menus.CreateMenu();
        var other = services.Menus.CreateMenu();
        var icon = new PixelBuffer(1, 1, new byte[] { 128, 32, 64, 255 });
        var name = "NetWiv owned About " + Guid.NewGuid().ToString("N");
        var metadata = new AboutMetadata { Name = name, Version = "2", ShortVersion = "1", Authors = ["Synthetic author"],
            Comments = "Plain <b>comment</b>", License = "Synthetic license", Website = "https://example.invalid/", Credits = "Plain <b>credits</b>", Icon = icon };
        var item = services.Menus.CreateItem(new() { Text = "About", Action = MenuAction.About, About = metadata });
        menu.SetItems(item);
        using var attachment = services.Menus.Attach(menu, parent);
        var command = WindowsAboutNative.GetMenuItemID(WindowsAboutNative.GetMenu(parent.Handle), 0);
        TaskCompletionSource accepted = new();
        var actionFailures = new List<Exception>(); services.Menus.ActionFailed += actionFailures.Add;

        // Selection queues the real request. Disable it before the dialog's admission turn.
        WindowsAboutNative.SendMessageW(parent.Handle, 0x111, command, 0);
        Check.That(services.Menus.GetRetainedImages(menu).Single() == icon, "Queued About must charge its exact snapshot icon before native admission.");
        item.Update(item.State with { Enabled = false });
        dispatcher.Until(dispatcher.InvokeAsync(() => true).AsTask());
        SpinAboutCleanup(dispatcher, services.Menus, menu);
        Check.That(actionFailures.Count == 0, "Revoked About admission is expected cancellation, not a native action failure.");
        item.Update(item.State with { Enabled = true });

        using (var automation = new DialogAutomation("About " + name, 1, true, () =>
        {
            // The native callback is on this fixture STA. Mutating/detaching/releasing here
            // proves the native HICON and immutable metadata outlive their original graph.
            item.Update(item.State with { About = metadata with { Name = "Replacement", Icon = new PixelBuffer(1, 1, new byte[] { 1, 2, 3, 255 }) } });
            attachment.Dispose(); menu.SetItems();
            Check.That(!services.Menus.TryReleaseDetached(item) && services.Menus.GetRetainedImages(menu).Single() == icon && services.Menus.GetRetainedImages(other).Count == 0,
                "A running About must retain and charge only its original root's old icon after same-node replacement.");
            parent.Dispose(); // The existing parent watcher must close the actual modal TaskDialog.
            accepted.TrySetResult();
        }))
        {
            WindowsAboutNative.SendMessageW(parent.Handle, 0x111, command, 0);
            dispatcher.Until(accepted.Task);
            automation.ThrowIfFailed();
        }
        SpinAboutCleanup(dispatcher, services.Menus, menu);
        Check.That(actionFailures.Count == 0 && services.Menus.TryReleaseDetached(menu, item), "Parent destruction must clean the native About and release its retired metadata pin.");

        using (var activeParent = new DialogParent())
        {
            var manager = new WindowsDialogManager(dispatcher, activeParent.Handle);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var automation = new DialogAutomation("About " + name, 1, true);
            var operation = manager.ShowAbout(metadata, activeParent, token: deadline.Token).AsTask();
            dispatcher.Until(operation); automation.ThrowIfFailed();
            Check.That(operation.IsCompletedSuccessfully && operation.Result == MessageDialogResult.Ok,
                "An actual TaskDialog with owned About metadata/icon must accept its native OK button.");
        }
        foreach (var pendingOnly in new[] { false, true })
        {
            using var stopParent = new DialogParent();
            var stopping = new WindowsDesktopServices(dispatcher);
            var stopRoot = stopping.Menus.CreateMenu();
            stopRoot.SetItems(stopping.Menus.CreateItem(new() { Text = "About", Action = MenuAction.About, About = metadata }));
            stopping.Menus.Attach(stopRoot, stopParent);
            var stopCommand = WindowsAboutNative.GetMenuItemID(WindowsAboutNative.GetMenu(stopParent.Handle), 0);
            Task? terminal = null;
            using var automation = pendingOnly ? null : new DialogAutomation("About " + name, 1, true,
                () => terminal = Task.Run(async () => await stopping.DisposeAsync()));
            WindowsAboutNative.SendMessageW(stopParent.Handle, 0x111, stopCommand, 0);
            if (pendingOnly)
            {
                using var started = new ManualResetEventSlim();
                terminal = Task.Run(async () => { var completion = stopping.DisposeAsync(); started.Set(); await completion; });
                Check.That(started.Wait(TimeSpan.FromSeconds(2)), "The pending-only fixture must close service admission before pumping its queued About.");
            }
            else dispatcher.Until(dispatcher.InvokeAsync(() => true).AsTask()); // Runs the owned modal request until native cancellation returns.
            Check.That(terminal is not null, "The native About must reach the owned service shutdown fixture.");
            dispatcher.Until(terminal!); terminal!.GetAwaiter().GetResult();
            automation?.ThrowIfFailed();
            Check.That(stopping.Menus.NativeReferenceCount == 0, "DisposeAsync terminal must follow native About/pending-request cleanup and exact pin release.");
        }
        ForceCollection();
        Console.WriteLine("PASS: Windows owned About acceptance, revocation, snapshot pixels and parent lifetime");
    }
    private static void SpinAboutCleanup(ModalDispatcher dispatcher, DesktopMenus menus, MenuRoot root)
    {
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (menus.GetRetainedImages(root).Count != 0 && timeout.Elapsed < TimeSpan.FromSeconds(5))
        { dispatcher.Until(dispatcher.InvokeAsync(() => true).AsTask()); Thread.Yield(); }
        Check.That(menus.GetRetainedImages(root).Count == 0, "Completed About must release its exact retained pixels on the owning UI thread.");
    }
}

internal static partial class WindowsAboutNative
{
    [LibraryImport("user32")] internal static partial nint GetMenu(nint window);
    [LibraryImport("user32")] internal static partial uint GetMenuItemID(nint menu, int position);
    [LibraryImport("user32")] internal static partial nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);
}
