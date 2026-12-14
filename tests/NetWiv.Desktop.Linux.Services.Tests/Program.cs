using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Linux;
using NetWiv.Desktop.Services;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Run these native service checks on Linux.");
if (args is ["--sway-placement"] or ["--sway-placement", "--input"]) { SwayPlacementChecks.Run(args.Length == 2); return; }
if (args.Contains("--x11-panel")) { X11PanelChecks.Run(); return; }
if (args.Contains("--images")) { LinuxImageChecks.Run(); return; }
if (args.Contains("--exclude-clipboard") && args.Contains("--synthetic-guest-clipboard"))
    throw new ArgumentException("Clipboard exclusion cannot be combined with the synthetic clipboard writer.");
if (args.Contains("--ayatana-baseline")) { AyatanaRecoveryBaseline.Run(args.Contains("--status-notifier-only")); return; }
if (args.Contains("--interaction")) { await LinuxInteractionChecks.RunAsync(args.Contains("--watcher-recovery"), args.Contains("--tray-only")); return; }
if (PathChecks.TryRun(args)) return;
if (GuestClipboardChecks.TryRun(args)) return;
var clipboardEnabled = !args.Contains("--exclude-clipboard");
if (!clipboardEnabled) Console.WriteLine("EXCLUDED: clipboard operations; this run is a partial services gate.");
await using var protocolFixture = Environment.GetEnvironmentVariable("NETWIV_TEST_PRIVATE_DBUS_CHILD") == "1" ? await DBusFixture.StartAsync() : null;
var backend = new LinuxDesktopBackend();
using var app = DesktopApplication.CreateBuilder(backend).Build();
var passed = 0;
Exception? checkFailure = null;
var checksCompleted = false;
app.Run(async session =>
{
    var first = await session.CreateWindowAsync(new WindowOptions { Id = "first", Title = "Synthetic services", Width = 480, Height = 320 }, new WebViewOptions { Source = new Uri("about:blank") });
    var second = await session.CreateWindowAsync(new WindowOptions { Id = "second", Title = "Synthetic second", Width = 320, Height = 240 }, new WebViewOptions { Source = new Uri("about:blank") });
    var services = await session.Dispatcher.InvokeAsync(() => new LinuxDesktopServices(session.Dispatcher));
    var releaseCallbacks = NewSignal();
    var callbackProbes = new ConcurrentQueue<Task<bool>>();
    void ProbePublicCallback() => callbackProbes.Enqueue(Task.Run(async () =>
    {
        await releaseCallbacks.Task;
        return await session.Dispatcher.InvokeAsync(() => true);
    }));
    try
    {
        Check(await session.Dispatcher.InvokeAsync(() =>
                services.Menus.SupportedActions.Contains(MenuAction.BringAllToFront) == (services.DisplayBackend == "GdkX11Display")),
            "BringAllToFront availability follows the selected X11 backend");
        await session.Dispatcher.InvokeAsync(() =>
        {
            foreach (var action in new[] { MenuAction.HideOthers, MenuAction.ShowAll, MenuAction.Services })
            {
                Check(!services.Menus.SupportedActions.Contains(action), $"Linux excludes {action}");
                try { services.Menus.CreateItem(new() { Text = action.ToString(), Action = action }); }
                catch (NotSupportedException) { continue; }
                throw new InvalidOperationException($"Linux accepted {action}.");
            }
            return true;
        });
        PortalResultOwnershipChecks.Verify(Check);
        if (protocolFixture is not null) await protocolFixture.VerifyAsync(session, services, ProbePublicCallback);
        var image = new PixelBuffer(2, 1, new byte[] { 255, 0, 0, 255, 0, 128, 255, 64 });
        if (clipboardEnabled)
        {
            await services.WriteClipboardTextAsync("Synthetic 한국어 🧪");
            Check(await services.ReadClipboardTextAsync() == "Synthetic 한국어 🧪", "GTK clipboard text");
            await services.WriteClipboardHtmlAsync("<b>Synthetic 한국어</b>");
            Check(await services.ReadClipboardHtmlAsync() == "<b>Synthetic 한국어</b>", "GTK clipboard HTML");
            await services.WriteClipboardImageAsync(image);
            var copied = await services.ReadClipboardImageAsync();
            Check(copied is not null && copied.Width == 2 && copied.Height == 1 && copied.Pixels.Span.SequenceEqual(image.Pixels.Span), "GTK clipboard RGBA");
            await services.ClearClipboardAsync();
            Check(await services.ReadClipboardImageAsync() is null, "GTK clears its owned clipboard selection");
        }
        Check(Enum.GetValues<DesktopFolder>().All(folder => Path.IsPathFullyQualified(services.GetDirectory(folder, "org.netwiv.synthetic"))), "GLib XDG directory mapping");
        await PathChecks.VerifyAsync(); Check(true, "isolated XDG executable/font overrides and relative fallback without directory creation");
        if (clipboardEnabled && Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") == "1")
        {
            await GuestClipboardChecks.VerifyAsync();
            Check(true, "actual guest HTML writer survives navigation, replaces/clears owned content and releases selection on stop");
        }
        await session.Dispatcher.InvokeAsync(() => { ImageDecodeChecks.Run(services, Check); return true; });
        var defaults = await session.Dispatcher.InvokeAsync(() =>
        {
            var menu = services.Menus.CreateMenu();
            var parent = services.Menus.CreateSubmenu("Default");
            parent.SetItems(services.Menus.CreateItem(new() { Text = "Default check", Checked = true, ThemeIcon = "document-open" }));
            menu.SetItems(parent);
            var attachment = services.Menus.AttachApplication(menu);
            Check(TestNative.gtk_check_menu_item_get_active(NativeLeaf(((INativeWindowHandle)first.Host).Handle)) != 0,
                "application menu applies to existing windows");
            return attachment;
        });
        var later = await session.CreateWindowAsync(new WindowOptions { Id = "later" }, new WebViewOptions { Source = new Uri("about:blank") });
        await session.Dispatcher.InvokeAsync(() =>
        {
            Check(TestNative.gtk_check_menu_item_get_active(NativeLeaf(((INativeWindowHandle)later.Host).Handle)) != 0,
                "application menu applies to future windows");
            defaults.Dispose();
            return true;
        });
        await later.CloseAsync();
        var activated = NewSignal();
        MenuAttachment? a = null, b = null;
        MenuNode? leaf = null;
        nint hiddenContent = 0;
        await session.Dispatcher.InvokeAsync(() =>
        {
            var menu1 = services.Menus.CreateMenu(); var menu2 = services.Menus.CreateMenu();
            var submenu = services.Menus.CreateSubmenu("Synthetic tools");
            leaf = services.Menus.CreateItem(new MenuItemOptions { Text = "Literal _ and &", Checked = true, CheckOnActivate = true, Icon = image, Shortcut = new Shortcut(ShortcutKey.K, ShortcutModifiers.Control) });
            submenu.SetItems(leaf); menu1.SetItems(submenu); menu2.SetItems(submenu);
            hiddenContent = TestNative.gtk_bin_get_child(((INativeWindowHandle)first.Host).Handle);
            TestNative.gtk_widget_hide(hiddenContent);
            a = services.Menus.Attach(menu1, (INativeWindowHandle)first.Host);
            b = services.Menus.Attach(menu2, (INativeWindowHandle)second.Host);
            Check(TestNative.gtk_widget_get_visible(hiddenContent) == 0, "menu projection preserves hidden content");
            services.Menus.Activated += node => { if (node.Id == leaf.Id) activated.TrySetResult(); };
            var native = NativeLeaf(((INativeWindowHandle)second.Host).Handle);
            Check(TestNative.gtk_check_menu_item_get_active(native) != 0, "shared GTK checked state");
            TestNative.gtk_menu_item_activate(native);
            Check(TestNative.gtk_check_menu_item_get_active(native) != 0, "GTK waits for the shared menu transaction");
            var duplicate = services.Menus.CreateItem(new MenuItemOptions { Text = "duplicate", Shortcut = new Shortcut(ShortcutKey.K, ShortcutModifiers.Primary) });
            try { menu1.SetItems(leaf, duplicate); throw new InvalidOperationException("Effective accelerator collision was accepted."); }
            catch (InvalidOperationException error) when (!error.Message.StartsWith("Effective", StringComparison.Ordinal)) { }
            Check(menu1.Items.Count == 1 && ReferenceEquals(menu1.Items[0], submenu), "failed menu preparation preserves graph");
            using var other = new LinuxDesktopServices(session.Dispatcher);
            try { other.Menus.Attach(other.Menus.CreateMenu(), (INativeWindowHandle)first.Host); throw new InvalidOperationException("Second GTK owner accepted."); }
            catch (InvalidOperationException error) when (!error.Message.StartsWith("Second", StringComparison.Ordinal)) { }
            a.Dispose(); a = null;
            leaf.Update(leaf.State with { Checked = true, Text = "Changed shared state" });
            Check(TestNative.gtk_check_menu_item_get_active(NativeLeaf(((INativeWindowHandle)second.Host).Handle)) != 0, "detach preserves remaining shared projection");
            TestNative.gtk_widget_show(hiddenContent);
            return true;
        });
        await activated.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await session.Dispatcher.InvokeAsync(() =>
        {
            Check(!leaf!.State.Checked && TestNative.gtk_check_menu_item_get_active(NativeLeaf(((INativeWindowHandle)second.Host).Handle)) == 0,
                "native GTK activation toggles logical and projected state");
            return true;
        });
        await session.Dispatcher.InvokeAsync(() => { b!.Dispose(); return true; });
        var roleWindow = await session.CreateWindowAsync(new WindowOptions { Id = "native-role", Width = 200, Height = 100 }, new WebViewOptions { Source = new Uri("about:blank") });
        var closeRole = NewSignal();
        MenuRoot? popupMenu = null;
        roleWindow.Closing += (_, args) => { args.Cancel = true; closeRole.TrySetResult(); };
        await session.Dispatcher.InvokeAsync(() =>
        {
            var menu = services.Menus.CreateMenu();
            popupMenu = menu;
            menu.SetItems(services.Menus.CreateItem(new MenuItemOptions { Text = "Native close", Action = MenuAction.CloseWindow }));
            using var attachment = services.Menus.Attach(menu, (INativeWindowHandle)roleWindow.Host);
            TestNative.gtk_menu_item_activate(ChildAt(ChildAt(TestNative.gtk_bin_get_child(((INativeWindowHandle)roleWindow.Host).Handle), 0), 0));
            try { menu.SetItems(services.Menus.CreateItem(new MenuItemOptions { Text = "Unsupported", Action = MenuAction.HideOthers })); throw new InvalidOperationException("Unsupported action was ignored."); }
            catch (NotSupportedException) { }
            return true;
        });
        await closeRole.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(!roleWindow.IsClosed, "GTK menu close action obeys managed veto and rejects unsupported roles");
        int references = await session.Dispatcher.InvokeAsync(() =>
        {
            int before = services.Menus.NativeReferenceCount;
            services.Menus.Popup(popupMenu!, (INativeWindowHandle)roleWindow.Host);
            Check(services.Menus.NativeReferenceCount > before, "GTK popup retains its native menu");
            return before;
        });
        await roleWindow.CloseAsync();
        await LinuxInteractionChecks.Eventually(
            async () => await session.Dispatcher.InvokeAsync(() => services.Menus.NativeReferenceCount) == references,
            "GTK parent destruction releases the popup");
        Check(roleWindow.IsClosed, "GTK popup lifetime follows parent destruction");
        await MenuLifetimeChecks.VerifyAsync(session, services, Check);
        await LinuxAboutChecks.VerifyAsync(session, services, Check);
        await LinuxHideChecks.VerifyAsync(session, services, first, second, Check);

        var openPath = Path.GetTempFileName();
        try
        {
            IOpenWithDialog openWith = services;
            var pending = openWith.ShowOpenWithDialogAsync(openPath, (INativeWindowHandle)first.Host).AsTask();
            var chooser = await FindDialog(session, "Open With");
            await session.Dispatcher.InvokeAsync(() =>
            {
                Check(TestNative.g_type_check_instance_is_a(chooser, TestNative.gtk_app_chooser_dialog_get_type()) != 0, "GTK Open With uses the native application chooser");
                TestNative.gtk_dialog_response(chooser, -6);
                return true;
            });
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { File.Delete(openPath); }
        var message = services.ShowMessageDialogAsync(new MessageDialogOptions { Title = "Synthetic message", Message = "Synthetic content", Buttons = MessageDialogButtons.YesNoCancel, YesLabel = "Continue", NoLabel = "Stop", CancelLabel = "Leave" }, (INativeWindowHandle)first.Host).AsTask();
        var dialog = await FindDialog(session, "Synthetic message");
        await session.Dispatcher.InvokeAsync(() =>
        {
            Check(Marshal.PtrToStringUTF8(TestNative.gtk_button_get_label(TestNative.gtk_dialog_get_widget_for_response(dialog, -8))) == "Continue", "GTK custom message button label");
            TestNative.gtk_dialog_response(dialog, -8); return true;
        });
        Check(await message == MessageDialogResult.Yes, "GTK async message response");
        var modalParent = await session.CreateWindowAsync(new WindowOptions { Id = "modal-parent", Width = 240, Height = 160 }, new WebViewOptions { Source = new Uri("about:blank") });
        var parentMessage = services.ShowMessageDialogAsync(new MessageDialogOptions { Title = "Synthetic parent message", Message = "Synthetic active modal", Buttons = MessageDialogButtons.OkCancel }, (INativeWindowHandle)modalParent.Host).AsTask();
        await FindDialog(session, "Synthetic parent message"); await modalParent.CloseAsync();
        Check(await parentMessage.WaitAsync(TimeSpan.FromSeconds(5)) == MessageDialogResult.Cancel, "active GTK message dialog cancels on parent destruction");
        modalParent = await session.CreateWindowAsync(new WindowOptions { Id = "modal-folder-parent", Width = 240, Height = 160 }, new WebViewOptions { Source = new Uri("about:blank") });
        var parentFolders = services.ShowFileDialogAsync(new FileDialogOptions { Title = "Synthetic parent folders", Kind = FileDialogKind.OpenFolders, InitialDirectory = Path.GetTempPath() }, (INativeWindowHandle)modalParent.Host).AsTask();
        dialog = await FindDialog(session, "Synthetic parent folders");
        await session.Dispatcher.InvokeAsync(() =>
        {
            var chooser = FindChooser(dialog);
            Check(chooser != 0 && TestNative.gtk_file_chooser_get_action(chooser) == 2 && TestNative.gtk_file_chooser_get_select_multiple(chooser) != 0, "native GTK multiple-folder chooser mode");
            return true;
        });
        await modalParent.CloseAsync();
        Check((await parentFolders.WaitAsync(TimeSpan.FromSeconds(5))).Outcome == DialogOutcome.CancelledByUser, "active GTK file dialog cancels on parent destruction");
        using (var cancellation = new CancellationTokenSource())
        {
            var waiting = services.ShowFileDialogAsync(new FileDialogOptions { Title = "Synthetic cancellation", Kind = FileDialogKind.OpenFiles, InitialDirectory = Path.GetTempPath() }, (INativeWindowHandle)first.Host, cancellation.Token).AsTask();
            await FindDialog(session, "Synthetic cancellation"); cancellation.Cancel();
            try { await waiting; throw new InvalidOperationException("Dialog caller cancellation was ignored."); } catch (OperationCanceledException) { }
            Check(true, "GTK async file cancellation");
        }
        if (services.DisplayBackend == "GdkX11Display")
        {
            var shortcut = new Shortcut(ShortcutKey.F12, ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Shift);
            var leases = await session.Dispatcher.InvokeAsync(() => services.RegisterShortcuts(shortcut));
            await session.Dispatcher.InvokeAsync(() =>
            {
                using var conflict = new LinuxDesktopServices(session.Dispatcher);
                try { conflict.RegisterShortcuts(shortcut); throw new InvalidOperationException("XCB conflict was accepted."); }
                catch (InvalidOperationException error) when (!error.Message.StartsWith("XCB conflict", StringComparison.Ordinal)) { }
                return true;
            });
            Check(true, "XCB checked grab and conflict rollback");
            if (Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") == "1")
            {
                var hotkey = NewSignal(); var released = NewSignal();
                leases[0].Activated += () => { ProbePublicCallback(); hotkey.TrySetResult(); };
                leases[0].Released += () => { ProbePublicCallback(); released.TrySetResult(); };
                TestNative.InjectShortcut(); await hotkey.Task.WaitAsync(TimeSpan.FromSeconds(10)); await released.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Check(true, "XCB native shortcut activation and release on owned display");
                if (clipboardEnabled)
                {
                    using (var owner = new TestNative.ClipboardOwner())
                    {
                        var reader = await session.Dispatcher.InvokeAsync(() => new LinuxDesktopServices(session.Dispatcher));
                        var pending = reader.ReadClipboardTextAsync().AsTask();
                        for (var i = 0; i < 100 && await session.Dispatcher.InvokeAsync(() => reader.PendingClipboardReadCount) == 0; i++) await Task.Delay(10);
                        Check(await session.Dispatcher.InvokeAsync(() => reader.PendingClipboardReadCount) == 1, "native clipboard read waits for owned unresponsive selection");
                        await reader.DisposeAsync();
                        try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); throw new InvalidOperationException("A disposed clipboard read remained active."); } catch (OperationCanceledException) { }
                        Check(await session.Dispatcher.InvokeAsync(() => reader.PendingClipboardReadCount) == 0, "service disposal terminates pending clipboard read ownership");
                    }
                    await services.WriteClipboardTextAsync("Synthetic replacement selection");
                    Check(await services.ReadClipboardTextAsync() == "Synthetic replacement selection", "late native selection cannot consume replacement read owner");
                }
            }
            await session.Dispatcher.InvokeAsync(() => { foreach (var lease in leases) lease.Dispose(); return true; });
        }
        else if (!services.SupportedCapabilities.GlobalHotkeyActivation)
        {
            try
            {
                await using var exported = await LinuxPortalParent.ExportAsync(session.Dispatcher, (INativeWindowHandle)first.Host, CancellationToken.None);
                Check(exported.Value.StartsWith("wayland:", StringComparison.Ordinal), "native Wayland portal parent export lifetime");
            }
            catch (NotSupportedException) { Console.WriteLine("UNAVAILABLE: compositor parent export protocol"); }
            try { await services.RegisterShortcutsAsync([new Shortcut(ShortcutKey.F12, ShortcutModifiers.Control)]); throw new InvalidOperationException("Absent portal was accepted."); }
            catch (NotSupportedException) { Console.WriteLine("UNAVAILABLE: native Wayland GlobalShortcuts portal"); }
        }
        var capabilities = await session.Dispatcher.InvokeAsync(() => services.SupportedCapabilities);
        if (!capabilities.Notifications)
        {
            try { await services.SendNotificationAsync(new NotificationOptions { ApplicationId = "org.netwiv.synthetic", Title = "Synthetic notification", Body = "Synthetic body" }); throw new InvalidOperationException("Absent notification service was accepted."); }
            catch (InvalidOperationException error) when (!error.Message.StartsWith("Absent", StringComparison.Ordinal)) { Console.WriteLine("UNAVAILABLE: notification daemon"); }
        }
        if (LinuxDesktopServices.LinuxTrayIcon.Available)
        {
            string? iconDirectory = null;
            await session.Dispatcher.InvokeAsync(() =>
            {
                try { services.CreateTrayIcon(new TrayIconOptions { Icon = image, MenuPolicy = TrayMenuPolicy.PrimaryAndContext }); throw new InvalidOperationException("An unsupported tray menu policy was ignored."); }
                catch (NotSupportedException) { }
                using var tray = services.CreateTrayIcon(new TrayIconOptions { Icon = image });
                MenuLifetimeChecks.VerifyTray(services, image, Check);
                iconDirectory = ((LinuxDesktopServices.LinuxTrayIcon)tray).IconDirectory;
                for (var index = 0; index < 64; index++) tray.SetIcon(image);
                if (Directory.GetFiles(iconDirectory).Length > 3) throw new InvalidOperationException("Live tray icon replacement retained unbounded image files.");
                tray.SetVisible(false); tray.SetVisible(true);
                try { tray.GetRectangle(); throw new InvalidOperationException("AppIndicator fabricated a tray rectangle."); } catch (NotSupportedException) { }
                return true;
            });
            Check(true, "AppIndicator ABI icon lifetime");
            Check(!Directory.Exists(iconDirectory), "repeated tray icon replacement bounds owned files and removes directory on dispose");
            if (!capabilities.Tray) Console.WriteLine("UNAVAILABLE: StatusNotifier host (visible tray acceptance skipped)");
        }
        if (!callbackProbes.IsEmpty)
        {
            await session.Dispatcher.InvokeSystemAsync(() => { ((QueuedUiDispatcher)session.Dispatcher).CloseAdmission(); return true; });
            releaseCallbacks.TrySetResult();
            foreach (var probe in callbackProbes)
            {
                try { await probe.WaitAsync(TimeSpan.FromSeconds(5)); throw new InvalidOperationException("A public shortcut callback inherited system cleanup admission."); }
                catch (InvalidOperationException error) when (!error.Message.StartsWith("A public", StringComparison.Ordinal)) { }
            }
            Check(true, "portal/XCB public callbacks cannot retain system admission in awaited continuations");
        }
        checksCompleted = true;
    }
    catch (Exception error) { checkFailure = error; throw; }
    finally
    {
        releaseCallbacks.TrySetResult();
        var firstDisposal = services.DisposeAsync().AsTask();
        var secondDisposal = services.DisposeAsync().AsTask();
        try { await Task.WhenAll(firstDisposal, secondDisposal); Check(ReferenceEquals(firstDisposal, secondDisposal), "concurrent service disposal shares native cleanup completion"); }
        finally { await session.StopAsync(); }
    }
});
if (checkFailure is not null) ExceptionDispatchInfo.Capture(checkFailure).Throw();
if (!checksCompleted) throw new InvalidOperationException("The native services checks did not reach completion.");
Check(backend.IsNativeStateReleased && LinuxWindow.CallbackRootCount == 0, "GTK service and backend native teardown");
Console.WriteLine($"PASS {passed}: Linux native services" + (clipboardEnabled ? "" : " (partial gate; clipboard excluded)"));
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Interlocked.Increment(ref passed); Console.WriteLine("PASS: " + description);
}
static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
static nint NativeLeaf(nint window)
{
    var box = TestNative.gtk_bin_get_child(window);
    var menu = ChildAt(box, 0);
    return ChildAt(TestNative.gtk_menu_item_get_submenu(ChildAt(menu, 0)), 0);
}
static nint ChildAt(nint container, int index)
{
    var children = TestNative.gtk_container_get_children(container);
    try
    {
        var node = children;
        for (var i = 0; i < index; i++) node = Marshal.ReadIntPtr(node, IntPtr.Size);
        return Marshal.ReadIntPtr(node);
    }
    finally { TestNative.g_list_free(children); }
}
static nint FindChooser(nint widget)
{
    if (TestNative.g_type_check_instance_is_a(widget, TestNative.gtk_file_chooser_widget_get_type()) != 0) return widget;
    if (TestNative.g_type_check_instance_is_a(widget, TestNative.gtk_container_get_type()) == 0) return 0;
    var list = TestNative.gtk_container_get_children(widget);
    try { for (var link = list; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size)) { var found = FindChooser(Marshal.ReadIntPtr(link)); if (found != 0) return found; } return 0; }
    finally { TestNative.g_list_free(list); }
}
static async Task<nint> FindDialog(DesktopSession session, string title)
{
    for (var attempt = 0; attempt < 200; attempt++)
    {
        var found = await session.Dispatcher.InvokeAsync(() =>
        {
            var windows = TestNative.gtk_window_list_toplevels();
            try
            {
                for (var node = windows; node != 0; node = Marshal.ReadIntPtr(node, IntPtr.Size))
                {
                    var window = Marshal.ReadIntPtr(node);
                    if (Marshal.PtrToStringUTF8(TestNative.gtk_window_get_title(window)) == title) return window;
                }
                return 0;
            }
            finally { TestNative.g_list_free(windows); }
        });
        if (found != 0) return found;
        await Task.Delay(10);
    }
    throw new TimeoutException("The synthetic dialog was not created.");
}
internal static partial class TestNative
{
    internal sealed class ClipboardOwner : IDisposable
    {
        private readonly nint display;
        private readonly nuint window;
        internal ClipboardOwner()
        {
            display = XOpenDisplay(0); if (display == 0) throw new InvalidOperationException("The owned X11 display is unavailable.");
            window = XCreateSimpleWindow(display, XDefaultRootWindow(display), 0, 0, 1, 1, 0, 0, 0);
            XSetSelectionOwner(display, XInternAtom(display, "CLIPBOARD", 0), window, 0); XSync(display, 0);
        }
        public void Dispose() { XDestroyWindow(display, window); XCloseDisplay(display); }
    }
    [LibraryImport("libX11.so.6")] private static partial nuint XDefaultRootWindow(nint display);
    [LibraryImport("libX11.so.6")] private static partial nuint XCreateSimpleWindow(nint display, nuint parent, int x, int y, uint width, uint height, uint borderWidth, nuint border, nuint background);
    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)] private static partial nuint XInternAtom(nint display, string name, int onlyIfExists);
    [LibraryImport("libX11.so.6")] private static partial void XSetSelectionOwner(nint display, nuint atom, nuint owner, nuint time);
    [LibraryImport("libX11.so.6")] private static partial int XSync(nint display, int discard);
    [LibraryImport("libX11.so.6")] private static partial void XDestroyWindow(nint display, nuint window);
    [LibraryImport("libgtk-3.so.0")] internal static partial nuint gtk_file_chooser_widget_get_type();
    [LibraryImport("libgtk-3.so.0")] internal static partial nuint gtk_container_get_type();
    [LibraryImport("libgobject-2.0.so.0")] internal static partial int g_type_check_instance_is_a(nint widget, nuint type);
    [LibraryImport("libgtk-3.so.0")] internal static partial int gtk_file_chooser_get_action(nint chooser);
    [LibraryImport("libgtk-3.so.0")] internal static partial int gtk_file_chooser_get_select_multiple(nint chooser);
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_dialog_get_widget_for_response(nint dialog, int response);
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_button_get_label(nint button);
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_bin_get_child(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_container_get_children(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_menu_item_get_submenu(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_menu_item_activate(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_menu_shell_deactivate(nint menu);
    [LibraryImport("libgtk-3.so.0")] internal static partial int gtk_check_menu_item_get_active(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial int gtk_widget_get_visible(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_widget_hide(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_widget_show(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_window_list_toplevels();
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_window_get_title(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial nuint gtk_app_chooser_dialog_get_type();
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_dialog_response(nint widget, int response);
    [LibraryImport("libglib-2.0.so.0")] internal static partial void g_list_free(nint list);
    [LibraryImport("libX11.so.6")] private static partial nint XOpenDisplay(nint name);
    [LibraryImport("libX11.so.6")] private static partial int XCloseDisplay(nint display);
    [LibraryImport("libX11.so.6")] private static partial byte XKeysymToKeycode(nint display, nuint symbol);
    [LibraryImport("libX11.so.6")] private static partial int XFlush(nint display);
    [LibraryImport("libXtst.so.6")] private static partial int XTestFakeKeyEvent(nint display, uint key, int press, nuint delay);
    internal static void InjectShortcut()
    {
        var display = XOpenDisplay(0);
        if (display == 0) throw new InvalidOperationException("The owned synthetic X11 display is unavailable.");
        try
        {
            var symbols = new nuint[] { 0xffe3, 0xffe9, 0xffe1, 0xffc9 };
            foreach (var symbol in symbols) XTestFakeKeyEvent(display, XKeysymToKeycode(display, symbol), 1, 0);
            foreach (var symbol in symbols.Reverse()) XTestFakeKeyEvent(display, XKeysymToKeycode(display, symbol), 0, 0);
            XFlush(display);
        }
        finally { XCloseDisplay(display); }
    }
}
