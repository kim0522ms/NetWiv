using NetWiv.Desktop;
using NetWiv.Desktop.MacOS;
using NetWiv.Desktop.Services;

// Enter AppKit before any asynchronous managed helper can leave the process
// main thread. The default path exercises those helpers separately.
if (args.Contains("--native", StringComparer.Ordinal)) return RunNative(args);
if (args.Contains("--images", StringComparer.Ordinal)) return RunImages();
MacFocusRequestTests.Run();
MacAboutMenuTests.Run();

try { MacActivationUrls.Copy(MacActivationUrls.MaximumUrls + 1, 0); throw new Exception("An oversized native URL count was accepted."); }
catch (InvalidDataException) { }
var copiedActivation = CopyActivationFixture("netwiv-synthetic://first/", "netwiv-synthetic://second/");
if (copiedActivation.Length != 2 || copiedActivation[0].Host != "first" || copiedActivation[1].Host != "second")
    throw new Exception("Borrowed native activation URLs were not independently copied in order.");
try { CopyActivationFixture(new string('a', 600_000), new string('b', 600_000)); throw new Exception("The aggregate native URL byte limit was ignored."); }
catch (InvalidDataException) { }

var interaction = new MacTrayInteraction();
var capturedGeneration = interaction.Generation;
var pointerDeliveries = 0;
var popups = 0;
void DeliverInteraction(long generation, Action? handler = null)
{
    if (!interaction.CanDeliver(generation)) return;
    pointerDeliveries++;
    handler?.Invoke();
    if (interaction.CanDeliver(generation)) popups++;
}
interaction.SetVisible(false);
DeliverInteraction(capturedGeneration);
interaction.SetVisible(true);
DeliverInteraction(capturedGeneration);
if (pointerDeliveries != 0 || popups != 0) throw new Exception("A hidden or re-shown tray accepted a queued interaction from its prior visibility.");
DeliverInteraction(interaction.Generation, () => { interaction.SetVisible(false); interaction.SetVisible(true); });
if (pointerDeliveries != 1 || popups != 0) throw new Exception("A tray handler's visibility change did not cancel the pending popup.");
capturedGeneration = interaction.Generation;
interaction.Invalidate();
DeliverInteraction(capturedGeneration);
if (pointerDeliveries != 1) throw new Exception("A menu ownership change retained a queued interaction.");
DeliverInteraction(interaction.Generation);
if (pointerDeliveries != 2 || popups != 1) throw new Exception("A fresh tray interaction was rejected.");
capturedGeneration = interaction.Generation;
interaction.Retire();
DeliverInteraction(capturedGeneration);
if (pointerDeliveries != 2) throw new Exception("A disposed tray delivered a queued interaction.");

if (System.Runtime.InteropServices.Marshal.SizeOf<MacServiceNative.StatusPointerData>() != 64 ||
    System.Runtime.InteropServices.Marshal.OffsetOf<MacServiceNative.StatusPointerData>(nameof(MacServiceNative.StatusPointerData.X)).ToInt32() != 16 ||
    System.Runtime.InteropServices.Marshal.OffsetOf<MacServiceNative.StatusPointerData>(nameof(MacServiceNative.StatusPointerData.RectangleX)).ToInt32() != 32)
    throw new Exception("The native status pointer callback layout changed.");
var nativePointer = new MacServiceNative.StatusPointerData { Kind = (int)TrayPointerEventKind.Click,
    Button = (int)TrayPointerButton.Left, State = (int)TrayPointerButtonState.Released, HasRectangle = 1,
    X = -10.5, Y = 21.25, RectangleX = -16, RectangleY = 16, RectangleWidth = 32, RectangleHeight = 16 };
var pointerCopy = MacTrayEvents.Copy(nativePointer);
nativePointer.X = 100;
if (pointerCopy.Position != new PhysicalPoint(-11, 21) || pointerCopy.Rectangle?.Size != new PhysicalSize(32, 16))
    throw new Exception("Native physical status coordinates were not copied before ingress returned.");
var contextPointer = pointerCopy with { Kind = TrayPointerEventKind.ContextMenu, Button = TrayPointerButton.Right };
if (MacTrayEvents.OpensMenu(TrayMenuPolicy.ContextOnly, pointerCopy) || !MacTrayEvents.OpensMenu(TrayMenuPolicy.ContextOnly, contextPointer) ||
    !MacTrayEvents.OpensMenu(TrayMenuPolicy.PrimaryAndContext, pointerCopy) || !MacTrayEvents.OpensMenu(TrayMenuPolicy.PrimaryAndContext, contextPointer) ||
    MacTrayEvents.OpensMenu(TrayMenuPolicy.None, contextPointer) ||
    !MacTrayEvents.OpensMenu(TrayMenuPolicy.PrimaryAndContext, pointerCopy with { Kind = TrayPointerEventKind.KeyboardActivate }) ||
    MacTrayEvents.OpensMenu(TrayMenuPolicy.ContextOnly, pointerCopy with { Kind = TrayPointerEventKind.KeyboardActivate }) ||
    MacTrayEvents.OpensMenu(TrayMenuPolicy.PrimaryAndContext, pointerCopy with { State = TrayPointerButtonState.Pressed }))
    throw new Exception("Tray menu policy did not distinguish primary/context activation from pointer press.");
try { MacTrayEvents.Copy(nativePointer with { X = double.NaN }); throw new Exception("Invalid status coordinates were accepted."); }
catch (InvalidDataException) { }

var nativeRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var refreshDeadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var abandonmentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var finishAbandonment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var identityLive = true;
var boundedRefresh = MacOSWindowHost.AwaitRefreshAsync(nativeRefresh.Task, refreshDeadline.Task, async () =>
{
    identityLive = false;
    abandonmentStarted.SetResult();
    await finishAbandonment.Task;
}).AsTask();
refreshDeadline.SetResult();
await abandonmentStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
if (boundedRefresh.IsCompleted) throw new Exception("Refresh released ownership before UI abandonment completed.");
finishAbandonment.SetResult();
try { await boundedRefresh.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("An unresponsive renderer left refresh pending."); }
catch (TimeoutException error) when (boundedRefresh.IsFaulted && error.Message.Contains("five seconds", StringComparison.Ordinal)) { }
nativeRefresh.SetResult();
if (identityLive || !boundedRefresh.IsFaulted) throw new Exception("A late native acknowledgement altered the abandoned refresh result.");
var acceptedRefresh = MacOSWindowHost.AwaitRefreshAsync(Task.CompletedTask, new TaskCompletionSource().Task,
    () => throw new Exception("A completed native refresh was abandoned.")).AsTask();
await acceptedRefresh;

var transition = new MacWindowStateTransition();
var rejected = transition.Begin(WindowState.Fullscreen);
transition.Fail(new InvalidOperationException("Synthetic native fullscreen refusal."));
try { await rejected; throw new Exception("A native fullscreen failure did not terminate its request."); }
catch (InvalidOperationException error) when (error.Message.Contains("Synthetic", StringComparison.Ordinal)) { }
var accepted = transition.Begin(WindowState.Maximized);
if (transition.Observe(WindowState.Normal) || accepted.IsCompleted) throw new Exception("An intermediate state completed the wrong transition.");
if (!transition.Observe(WindowState.Maximized)) throw new Exception("The requested state did not complete.");
await accepted;
transition.Fail(new InvalidOperationException("A late callback must not replace the terminal state."));
if (!accepted.IsCompletedSuccessfully || transition.Pending) throw new Exception("A late native event altered the completed transition.");
var closed = transition.Begin(WindowState.Fullscreen);
transition.Fail(new ObjectDisposedException("Synthetic window close."));
try { await closed; throw new Exception("Close left a native transition pending."); }
catch (ObjectDisposedException) { }
if (MacShortcuts.Normalize(new Shortcut(ShortcutKey.A, ShortcutModifiers.Primary)) !=
    MacShortcuts.Normalize(new Shortcut(ShortcutKey.A, ShortcutModifiers.Super))) throw new Exception("Primary does not resolve to Command.");
if (MacShortcuts.CarbonModifiers(new Shortcut(ShortcutKey.A, ShortcutModifiers.Control)) ==
    MacShortcuts.CarbonModifiers(new Shortcut(ShortcutKey.A, ShortcutModifiers.Primary))) throw new Exception("Control was incorrectly treated as Command.");
if (MacShortcuts.MenuKey(ShortcutKey.F1) != "\uF704" || MacShortcuts.MenuKey(ShortcutKey.F24) != "\uF71B")
    throw new Exception("The Cocoa function-key range is incorrect.");
var extensions = MacDesktopServices.FlattenExtensions([new("Images", [".png", "PNG", "jpg"])]);
if (extensions != "png\njpg") throw new Exception("File dialog extension normalization failed.");
try
{
    MacDesktopServices.FlattenExtensions([new("Invalid", ["png\njpg"])]);
    throw new Exception("A multiline file extension was accepted.");
}
catch (ArgumentException) { }
Console.WriteLine("PASS: managed Mac activation bounds/copy, tray queued visibility/ownership fences and callback layout/coordinates/menu policies, refresh timeout/abandonment, transition failure/close liveness, modifier identity and filter validation. This does not execute AppKit.");

return 0;

static int RunImages()
{
    if (!OperatingSystem.IsMacOS() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64)
    {
        Console.Error.WriteLine("UNAVAILABLE: native image checks require macOS arm64.");
        return 2;
    }
    var lifecycle = new NativeServicesLifecycle();
    var builder = DesktopApplication.CreateBuilder(new MacOSDesktopBackend());
    builder.ExitOnLastWindowClose = false;
    builder.Lifecycles.Add(lifecycle);
    using var app = builder.Build();
    Task? work = null;
    var checks = 0;
    try { app.Run(session => { work = Check(session); return new ValueTask(work); }); }
    finally { work?.GetAwaiter().GetResult(); }
    if (work is null) throw new InvalidOperationException("The native image fixture did not start.");
    Console.WriteLine($"PASS: {checks} actual AppKit PNG/ICO decode checks");
    return 0;

    async Task Check(DesktopSession session)
    {
        try
        {
            await session.Dispatcher.InvokeAsync(() =>
            {
                ImageDecodeChecks.Run(lifecycle.Services!, (condition, label) =>
                {
                    if (!condition) throw new InvalidOperationException(label);
                    checks++;
                });
                return true;
            });
        }
        finally { await session.StopAsync(); }
    }
}

static int RunNative(string[] args)
{
    if (!OperatingSystem.IsMacOS() || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64)
    {
        Console.Error.WriteLine("UNAVAILABLE: native service checks require an interactive macOS arm64 session.");
        return 2;
    }
    var lifecycle = new NativeServicesLifecycle();
    var builder = DesktopApplication.CreateBuilder(new MacOSDesktopBackend());
    builder.Lifecycles.Add(lifecycle);
    using var app = builder.Build();
    app.Run(async session =>
    {
        var window = await session.CreateWindowAsync(new WindowOptions { Width = 500, Height = 350, Title = "NetWiv synthetic AppKit services" },
            new WebViewOptions { ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", "<!doctype html><p>Synthetic service checks</p>"u8.ToArray())) });
        var services = lifecycle.Services!;
        var icon = new PixelBuffer(2, 1, [255, 0, 0, 255, 0, 255, 0, 255]);
        await session.Dispatcher.InvokeAsync(() =>
        {
            var roleRoot = services.Menus.CreateMenu();
            var applicationMenu = services.Menus.CreateSubmenu("Synthetic application");
            var servicesRole = services.Menus.CreateItem(new() { Text = "Services", Action = MenuAction.Services });
            applicationMenu.SetItems(servicesRole,
                services.Menus.CreateItem(new() { Text = "Fullscreen", Action = MenuAction.Fullscreen }),
                services.Menus.CreateItem(new() { Text = "Bring all to front", Action = MenuAction.BringAllToFront }));
            roleRoot.SetItems(applicationMenu);
            using (services.Menus.AttachApplication(roleRoot)) { }
            try { using var invalidTray = services.CreateTrayIcon(new() { Menu = roleRoot }); throw new Exception("A tray accepted the main-menu Services role."); }
            catch (NotSupportedException) { }
            MacAboutMenuTests.RunNative(session.Dispatcher);
            var root = services.Menus.CreateMenu();
            var submenu = services.Menus.CreateSubmenu("Synthetic");
            var item = services.Menus.CreateItem(new MenuItemOptions { Text = "Synthetic item", Icon = icon,
                Shortcut = new Shortcut(ShortcutKey.F20, ShortcutModifiers.Primary | ShortcutModifiers.Shift) });
            submenu.SetItems(item); root.SetItems(submenu);
            using var attachment = services.Menus.Attach(root, (INativeWindowHandle)window.Host);
            item.Update(item.State with { Checked = true });
            using (var competitor = new MacDesktopServices(session.Dispatcher))
            {
                services.SetDockProgress(new(TaskbarProgressState.Normal, .25));
                var conflictingProgress = false;
                try { competitor.SetDockProgress(new(TaskbarProgressState.Normal, .6)); }
                catch (InvalidOperationException) { conflictingProgress = true; }
                if (!conflictingProgress) throw new Exception("Another service replaced the application Dock progress.");
                foreach (var state in new[] { TaskbarProgressState.Indeterminate, TaskbarProgressState.Paused, TaskbarProgressState.Error, TaskbarProgressState.None })
                    services.SetDockProgress(new(state, .5));
                competitor.SetDockProgress(new(TaskbarProgressState.Normal, .1));
                var competingRoot = competitor.Menus.CreateMenu();
                competingRoot.SetItems(competitor.Menus.CreateSubmenu("Competing synthetic menu"));
                var windowConflict = false;
                try { using var conflicting = competitor.Menus.Attach(competingRoot, (INativeWindowHandle)window.Host); }
                catch (InvalidOperationException) { windowConflict = true; }
                if (!windowConflict) throw new Exception("A second service claimed the same native window menu.");
                using (services.Menus.AttachApplication(root))
                {
                    var applicationConflict = false;
                    try { using var conflicting = competitor.Menus.AttachApplication(competingRoot); }
                    catch (InvalidOperationException) { applicationConflict = true; }
                    if (!applicationConflict) throw new Exception("A second service claimed the native application menu.");
                }
                using var releasedClaim = competitor.Menus.AttachApplication(competingRoot);
            }
            using var tray = services.CreateTrayIcon(new TrayIconOptions { Tooltip = "Synthetic NetWiv service check", Icon = icon, Menu = root });
            try { submenu.SetItems(item, servicesRole); throw new Exception("An attached tray graph accepted a Services role mutation."); }
            catch (NotSupportedException) { }
            if (submenu.Items.Count != 1 || !ReferenceEquals(submenu.Items[0], item)) throw new Exception("Rejected tray role mutation changed the graph.");
            services.SetDockProgress(new(TaskbarProgressState.Normal, 1));
            services.SetDockProgress(new(TaskbarProgressState.None));
            if (tray is not IInteractiveDesktopTrayIcon interactive || interactive.InteractionCapabilities is not
                { PointerButtons: true, PointerTracking: true, KeyboardActivation: true, ClickMenuPolicy: true, EventCoordinates: true })
                throw new Exception("AppKit tray interaction capabilities are incorrect.");
            interactive.SetMenuPolicy(TrayMenuPolicy.None);
            interactive.SetMenuPolicy(TrayMenuPolicy.PrimaryAndContext);
            interactive.SetMenuPolicy(TrayMenuPolicy.ContextOnly);
            if (tray.GetRectangle() is not { Size.Width: > 0, Size.Height: > 0 }) throw new Exception("Status item has no native rectangle.");
            tray.Update("Synthetic updated", root); tray.SetVisible(false); tray.SetVisible(true);
            var pinnedRoot = services.Menus.CreateMenu();
            using (var pinnedTray = services.CreateTrayIcon(new TrayIconOptions { Icon = icon, Menu = pinnedRoot }))
            {
                var retained = false;
                try { services.Menus.ReleaseDetached(pinnedRoot); }
                catch (InvalidOperationException) { retained = true; }
                if (!retained) throw new Exception("A live native tray failed to retain its menu graph.");
                pinnedTray.Update("Synthetic detached graph", null);
                services.Menus.ReleaseDetached(pinnedRoot);
            }
            var keys = services.RegisterShortcuts(new Shortcut(ShortcutKey.F19, ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Shift));
            foreach (var key in keys) key.Dispose();
            var directories = services.GetDirectories("netwiv.synthetic.check");
            if (!Path.IsPathFullyQualified(directories.Data)) throw new Exception("Native app directories were not resolved.");
            return true;
        });
        if (!args.Contains("--without-panels", StringComparer.Ordinal))
        {
        using var cancel = new CancellationTokenSource();
        Console.WriteLine("AppKit fixture: cancelling the synthetic message sheet.");
        try
        {
            var admitted = services.ShowMessageDialogAsync(new MessageDialogOptions { Title = "Synthetic cancellation", Message = "This synthetic sheet closes automatically.", OkLabel = "Synthetic accept" },
                (INativeWindowHandle)window.Host, cancel.Token).AsTask();
            await session.Dispatcher.InvokeAsync(() => true);
            if (admitted.IsCompleted) throw new Exception("Sheet completed before cancellation.");
            cancel.Cancel();
            await admitted.WaitAsync(TimeSpan.FromSeconds(30));
            throw new Exception("The synthetic sheet was not cancelled.");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        var messageParent = await session.CreateWindowAsync(new WindowOptions { Id = "message-parent", Title = "Synthetic active sheet parent" });
        Console.WriteLine("AppKit fixture: closing an admitted message-sheet parent.");
        var message = services.ShowMessageDialogAsync(new MessageDialogOptions { Title = "Synthetic parent close", Message = "The admitted sheet closes with its parent." },
            (INativeWindowHandle)messageParent.Host).AsTask();
        // This UI marker follows dialog admission, so the native begin-sheet call
        // has returned before the parent is closed. Apple execution is required to
        // validate actual presentation and cancellation callbacks.
        await session.Dispatcher.InvokeAsync(() => true);
        await messageParent.CloseAsync();
        if (await message.WaitAsync(TimeSpan.FromSeconds(10)) != MessageDialogResult.Cancel)
            throw new Exception("Closing an admitted message-sheet parent did not cancel its dialog.");
        var fileParent = await session.CreateWindowAsync(new WindowOptions { Id = "file-parent", Title = "Synthetic file sheet parent" });
        Console.WriteLine("AppKit fixture: closing an admitted file-sheet parent.");
        var file = services.ShowFileDialogAsync(new FileDialogOptions { Kind = FileDialogKind.OpenFolders, Title = "Synthetic parent close" },
            (INativeWindowHandle)fileParent.Host).AsTask();
        await session.Dispatcher.InvokeAsync(() => true);
        await fileParent.CloseAsync();
        if ((await file.WaitAsync(TimeSpan.FromSeconds(10))).Outcome != DialogOutcome.CancelledByUser)
            throw new Exception("Closing an admitted file-sheet parent did not cancel its dialog.");
        }
        if (args.Contains("--tray-interaction", StringComparer.Ordinal)) await MacTrayInteractionSmoke.RunAsync(session.Dispatcher, services, icon);
        if (args.Contains("--clipboard", StringComparer.Ordinal))
        {
            // Only read after replacing every clipboard format with synthetic data.
            await services.WriteClipboardTextAsync("NetWiv synthetic clipboard");
            if (await services.ReadClipboardTextAsync() != "NetWiv synthetic clipboard") throw new Exception("Pasteboard text roundtrip failed.");
            await services.WriteClipboardHtmlAsync("<b>synthetic</b>");
            if (await services.ReadClipboardHtmlAsync() != "<b>synthetic</b>") throw new Exception("Pasteboard HTML roundtrip failed.");
            await services.WriteClipboardImageAsync(icon);
            var read = await services.ReadClipboardImageAsync();
            if (read is null || read.Width != icon.Width || read.Height != icon.Height || !read.Pixels.Span.SequenceEqual(icon.Pixels.Span))
                throw new Exception("Pasteboard opaque RGBA roundtrip failed.");
            await services.ClearClipboardAsync();
            if (await services.ReadClipboardTextAsync() is not null || await services.ReadClipboardImageAsync() is not null)
                throw new Exception("Pasteboard clear left synthetic content available.");
        }
        await session.StopAsync();
    });
    Console.WriteLine("PASS: native synthetic AppKit menu/status ownership and graph retention, Carbon registration/removal and directories. " +
        (args.Contains("--without-panels", StringComparer.Ordinal) ? "Common file/message panels explicitly excluded; owned About panel checked." : "Sheet cancellation passed.") +
        " Clipboard runs only with --clipboard.");
    return 0;
}

static Uri[] CopyActivationFixture(params string[] values)
{
    var pointers = new nint[values.Length];
    var array = System.Runtime.InteropServices.Marshal.AllocHGlobal(values.Length * IntPtr.Size);
    try
    {
        for (var index = 0; index < values.Length; index++)
        {
            pointers[index] = System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8(values[index]);
            System.Runtime.InteropServices.Marshal.WriteIntPtr(array, index * IntPtr.Size, pointers[index]);
        }
        return MacActivationUrls.Copy((nuint)values.Length, array);
    }
    finally
    {
        foreach (var value in pointers) System.Runtime.InteropServices.Marshal.FreeCoTaskMem(value);
        System.Runtime.InteropServices.Marshal.FreeHGlobal(array);
    }
}

internal sealed class NativeServicesLifecycle : IDesktopLifecycle
{
    internal MacDesktopServices? Services;
    public async ValueTask StartAsync(DesktopSession session, CancellationToken cancellationToken) =>
        Services = await session.Dispatcher.InvokeSystemAsync(() => new MacDesktopServices(session.Dispatcher), cancellationToken);
    public async ValueTask StopAsync(DesktopSession session, CancellationToken cancellationToken)
    {
        if (Services is { } services) await services.DisposeAsync();
    }
}
