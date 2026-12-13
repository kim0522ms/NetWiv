using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

if (args.Contains("--clipboard-private") || args.Contains("--clipboard-private-child"))
{
    WindowsClipboardNativeTests.Run(args.Contains("--clipboard-private-child"));
    return;
}
var dispatcher = new TestDispatcher();
if (args.Contains("--images"))
{
    using var services = new WindowsDesktopServices(dispatcher);
    var count = 0;
    ImageDecodeChecks.Run(services, (condition, message) => { Check.That(condition, message); count++; });
    Console.WriteLine($"PASS: {count} Windows image decoding checks");
    return;
}
Check.Throws<ArgumentException>(() => OpenWithFile.Validate("relative.txt"));
Check.Throws<ArgumentException>(() => OpenWithFile.Validate("https://example.invalid/file"));
Check.Throws<ArgumentException>(() => OpenWithFile.Validate(Path.GetTempPath() + "\0.txt"));
Check.Throws<FileNotFoundException>(() => OpenWithFile.Validate(Path.GetTempPath()));
Check.Throws<FileNotFoundException>(() => OpenWithFile.Validate(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName())));
var existing = Path.GetTempFileName();
try { Check.That(OpenWithFile.Validate(existing) == Path.GetFullPath(existing), "Open With preserves an existing file."); }
finally { File.Delete(existing); }
GraphTests.Run(dispatcher);
var standalone = new QueuedUiDispatcher(static () => { });
foreach (var driver in new IMenuDriver[] { new WindowsMenuDriver(dispatcher: standalone), new LinuxMenuDriver(standalone, x11: true) })
{
    using var menus = new DesktopMenus(standalone, driver);
    Check.That(!menus.SupportsApplicationMenu && !menus.SupportedActions.Contains(MenuAction.BringAllToFront),
        "A standalone dispatcher must not advertise backend-owned windows.");
    Check.Throws<NotSupportedException>(() => menus.AttachApplication(menus.CreateMenu()));
    foreach (var action in new[] { MenuAction.BringAllToFront, MenuAction.HideOthers, MenuAction.ShowAll, MenuAction.Services })
        Check.Throws<NotSupportedException>(() => menus.CreateItem(new() { Text = action.ToString(), Action = action }));
}
MenuOccurrenceTests.Run(dispatcher);
MenuReclamationTests.Run(dispatcher);
MenuOwnerTests.Run();
NotificationTests.Run();
AboutTests.Run(dispatcher);
WindowsExtendedTests.RunPixels();
WindowsTrayTests.RunState();
if (args.Contains("--native")) NativeTests.Run(dispatcher, args.Contains("--shell"));
if (args.Contains("--dialogs")) WindowsExtendedTests.RunDialogs();
if (args.Contains("--about")) WindowsExtendedTests.RunAbout();
Console.WriteLine("PASS: desktop services graph, transactions and CF_HTML" + (args.Contains("--native") ? "; Windows direct ABI" : ""));

internal static class Check
{
    internal static void That(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    internal static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }
}

internal sealed class TestDispatcher : IUiDispatcher, INativeMessageFilterSource
{
    private readonly int thread = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<Action> queue = new();
    private readonly TestFilters filters = new();
    public INativeMessageFilterRegistry NativeMessageFilters => filters;
    internal int FilterCount => filters.Count;
    internal bool FilterMessage(nint target, uint message, nuint wParam, nint lParam) => filters.Process(target, message, wParam, lParam);
    public bool CheckAccess() => thread == Environment.CurrentManagedThreadId;
    public void Post(Action work) => queue.Enqueue(work);
    public ValueTask<T> InvokeAsync<T>(Func<T> work, CancellationToken beforeAdmission = default)
    {
        beforeAdmission.ThrowIfCancellationRequested();
        if (CheckAccess()) return ValueTask.FromResult(work());
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue(() => { try { completion.TrySetResult(work()); } catch (Exception error) { completion.TrySetException(error); } });
        return new ValueTask<T>(completion.Task);
    }
    internal void Drain() { while (queue.TryDequeue(out var next)) next(); }
    private sealed class TestFilters : INativeMessageFilterRegistry
    {
        private readonly List<Func<nint, uint, nuint, nint, bool>> active = [];
        internal int Count => active.Count;
        public IDisposable Register(Func<nint, uint, nuint, nint, bool> filter) { active.Add(filter); return new Subscription(() => active.Remove(filter)); }
        internal bool Process(nint target, uint message, nuint wParam, nint lParam) => active.ToArray().Any(f => f(target, message, wParam, lParam));
        private sealed class Subscription(Action remove) : IDisposable { public void Dispose() => remove(); }
    }
}

internal sealed class TestDriver : IMenuDriver
{
    public Action<long>? Activate { get; set; }
    public Action<nint>? WindowDestroyed { get; set; }
    internal MenuAttachmentSnapshot[] Current { get; private set; } = [];
    internal bool FailNext { get; set; }
    public void Replace(IReadOnlyList<MenuAttachmentSnapshot> attachments)
    {
        if (FailNext) { FailNext = false; throw new IOException("Synthetic native preparation failure."); }
        Current = attachments.ToArray();
    }
    public void Dispose() { }
}

internal sealed record TestWindow(nint Handle, string Platform = "windows") : INativeWindowHandle;

internal static class GraphTests
{
    internal static void Run(TestDispatcher dispatcher)
    {
        var driver = new TestDriver();
        using var menus = new DesktopMenus(dispatcher, driver);
        var root = menus.CreateMenu();
        var alternate = menus.CreateMenu();
        var shared = menus.CreateSubmenu("Shared");
        var shortcut = new Shortcut(ShortcutKey.F24, ShortcutModifiers.Control);
        var item = menus.CreateItem(new() { Text = "Action", Shortcut = shortcut });
        shared.SetItems(item);
        root.SetItems(shared, shared);
        alternate.SetItems(shared);
        using var first = menus.Attach(root, new TestWindow(1));
        using var second = menus.Attach(alternate, new TestWindow(2));
        Check.Throws<InvalidOperationException>(() => menus.Attach(root, new TestWindow(1)));
        Check.That(driver.Current[0].Menu.Shortcuts.Count == 1, "Repeated subtree must share one accelerator.");
        root.SetItems(shared);
        Check.That(driver.Current[0].Menu.Shortcuts.Count == 1, "Removing one path must retain the shortcut.");
        item.Update(item.State with { Checked = true, Text = "Changed" });
        Check.That(driver.Current.All(a => a.Menu.Items[0].Children[0].Options.Checked), "Shared checked state must propagate to both windows.");
        driver.FailNext = true;
        Check.Throws<IOException>(() => item.Update(item.State with { Checked = false }));
        Check.That(item.State.Checked && driver.Current.All(a => a.Menu.Items[0].Children[0].Options.Checked), "Failed update must preserve native and logical state.");
        driver.FailNext = true;
        Check.Throws<IOException>(() => root.SetItems());
        Check.That(root.Items.Count == 1, "Failed child transaction must preserve graph.");
        Check.Throws<InvalidOperationException>(() => shared.SetItems(shared));
        var nested = menus.CreateSubmenu("Nested");
        shared.SetItems(nested);
        Check.Throws<InvalidOperationException>(() => nested.SetItems(shared));
        shared.SetItems(item);
        var duplicate = menus.CreateItem(new() { Text = "Conflict", Shortcut = shortcut });
        Check.Throws<InvalidOperationException>(() => root.SetItems(shared, duplicate));
        Check.That(root.Items.Count == 1, "Shortcut conflict must preserve graph.");
        using var other = new DesktopMenus(dispatcher, new TestDriver());
        Check.Throws<ArgumentException>(() => root.SetItems(other.CreateSeparator()));
        Check.Throws<ArgumentException>(() => menus.CreateItem(new() { Text = "Bad\ttext" }));
        item.Update(item.State with { Enabled = false });
        Check.That(driver.Current.All(a => a.Menu.Shortcuts.Count == 0), "Disabled commands cannot be accelerated.");
        item.Update(item.State with { Enabled = true });
        shared.Update(shared.State with { Enabled = false });
        Check.That(driver.Current.All(a => a.Menu.Shortcuts.Count == 0), "Disabled ancestors must suppress descendant accelerators.");
        shared.Update(shared.State with { Enabled = true });
        var count = 0;
        menus.Activated += activated => { Check.That(ReferenceEquals(item, activated), "Stable activation identity."); count++; second.Dispose(); };
        driver.Activate!(item.Id);
        Check.That(count == 0, "Native activation must queue user code.");
        dispatcher.Drain();
        Check.That(count == 1 && driver.Current.Length == 1, "Callback disposal must leave the other attachment live.");
        first.Dispose();
        first.Dispose();
        Check.That(driver.Current.Length == 0, "Detaching every root must remove every accelerator table.");
        root.SetItems(shared, shared);
        Check.That(root.Items.Count == 2, "Detachment must not destroy the shared logical graph.");
        HtmlTests();
        RetryTests();
        var stoppedDriver = new TestDriver();
        var stopped = new DesktopMenus(dispatcher, stoppedDriver);
        var stoppedItem = stopped.CreateItem(new() { Text = "Closing" });
        var stoppedEvents = 0;
        stopped.Activated += _ => stoppedEvents++;
        stoppedDriver.Activate!(stoppedItem.Id);
        stopped.Dispose();
        stopped.Dispose();
        dispatcher.Drain();
        Check.That(stoppedEvents == 0, "Queued callbacks must be suppressed after owner disposal.");
        Check.Throws<ObjectDisposedException>(() => stopped.CreateMenu());
    }

    private static void RetryTests()
    {
        var dispatcher = new RetryDispatcher();
        var attempts = 0;
        var result = WindowsClipboard.RetryAsync(dispatcher, () => ++attempts == 3
            ? new ClipboardAttempt<int>(true, 42) : new ClipboardAttempt<int>(false, 0, 5), default).AsTask().GetAwaiter().GetResult();
        Check.That(result == 42 && attempts == 3, "Busy retry must eventually return the admitted result.");
        attempts = 0;
        Check.Throws<System.ComponentModel.Win32Exception>(() => WindowsClipboard.RetryAsync(dispatcher,
            () => { attempts++; return new ClipboardAttempt<int>(false, 0, 5); }, default).AsTask().GetAwaiter().GetResult());
        Check.That(attempts == 8, "Clipboard retries must be bounded.");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        attempts = 0;
        Check.Throws<OperationCanceledException>(() => WindowsClipboard.RetryAsync(dispatcher,
            () => { attempts++; return new ClipboardAttempt<int>(true, 1); }, cancelled.Token).AsTask().GetAwaiter().GetResult());
        Check.That(attempts == 0, "Before-admission cancellation must not touch clipboard state.");
        using var afterAdmission = new CancellationTokenSource();
        result = WindowsClipboard.RetryAsync(dispatcher, () =>
        {
            afterAdmission.Cancel();
            return new ClipboardAttempt<int>(true, 7);
        }, afterAdmission.Token).AsTask().GetAwaiter().GetResult();
        Check.That(result == 7, "Successful mutation must return its result even after cancellation.");
    }

    private sealed class RetryDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action work) => throw new NotSupportedException();
        public ValueTask<T> InvokeAsync<T>(Func<T> work, CancellationToken beforeAdmission = default)
        {
            beforeAdmission.ThrowIfCancellationRequested();
            return ValueTask.FromResult(work());
        }
    }

    private static void HtmlTests()
    {
        const string fragment = "<b>한글 🪟 &amp; café</b>";
        var encoded = WindowsClipboard.EncodeHtml(fragment);
        Check.That(WindowsClipboard.DecodeHtml(encoded) == fragment, "CF_HTML offsets must count UTF-8 bytes.");
        Check.That(encoded[^1] == 0, "CF_HTML needs a terminal NUL.");
        Check.Throws<InvalidDataException>(() => WindowsClipboard.DecodeHtml(Encoding.UTF8.GetBytes("Version:0.9\r\nStartFragment:9999\r\nEndFragment:99999\r\n")));
        Check.Throws<InvalidDataException>(() => WindowsClipboard.DecodeHtml(Encoding.UTF8.GetBytes("no offsets")));
        Check.Throws<ArgumentException>(() => WindowsClipboard.EncodeHtml("bad\0fragment"));
    }
}

internal static partial class NativeTests
{
    internal static void Run(TestDispatcher dispatcher, bool shell)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The native scenario requires Windows.");
        using var services = new WindowsDesktopServices(dispatcher);
        WindowsExtendedTests.RunNativePixels(services);
        WindowsMenuAdmissionTests.Run(dispatcher);
        var root = services.Menus.CreateMenu();
        var submenu = services.Menus.CreateSubmenu("Actions");
        var item = services.Menus.CreateItem(new() { Text = "Literal & action", CheckOnActivate = true, Shortcut = new Shortcut(ShortcutKey.F24, ShortcutModifiers.None), Icon = new PixelBuffer(1, 1, [255, 0, 0, 128]) });
        Check.That(services.SupportedCapabilities.MenuAccelerators, "Native-loop registry must be detected automatically.");
        Check.That(services.Menus.SupportedActions.Contains(MenuAction.Copy), "Windows edit roles must be available.");
        submenu.SetItems(item);
        root.SetItems(submenu, submenu);
        var firstWindow = CreateWindowExW(0, "STATIC", "NetWiv service test", 0x00CF0000, 0, 0, 320, 200, 0, 0, 0, 0);
        var secondWindow = CreateWindowExW(0, "STATIC", "NetWiv service test", 0x00CF0000, 0, 0, 320, 200, 0, 0, 0, 0);
        Check.That(firstWindow != 0 && secondWindow != 0, "Native test windows must be created.");
        try
        {
            using var first = services.Menus.Attach(root, new TestWindow(firstWindow));
            using var second = services.Menus.Attach(root, new TestWindow(secondWindow));
            var menuBeforeFailure = GetMenu(firstWindow);
            Check.Throws<PlatformNotSupportedException>(() => services.Menus.Attach(root, new TestWindow((nint)1, "gtk3")));
            Check.That(GetMenu(firstWindow) == menuBeforeFailure, "Native preparation failure must retain prior window attachments.");
            var primary = services.Menus.CreateItem(new() { Text = "Primary alias", Shortcut = new Shortcut(ShortcutKey.F24, ShortcutModifiers.Primary) });
            var control = services.Menus.CreateItem(new() { Text = "Control alias", Shortcut = new Shortcut(ShortcutKey.F24, ShortcutModifiers.Control) });
            Check.Throws<InvalidOperationException>(() => root.SetItems(primary, control));
            Check.That(root.Items.Count == 2 && GetMenu(firstWindow) == menuBeforeFailure, "Effective Primary/Control collisions must fail before native or logical replacement.");
            item.Update(item.State with { Checked = true });
            foreach (var window in new[] { firstWindow, secondWindow })
            {
                var menu = GetMenu(window);
                Check.That(GetMenuItemCount(menu) == 2, "Two submenu representations must exist.");
                foreach (var index in new[] { 0, 1 })
                    Check.That((GetMenuState(GetSubMenu(menu, index), 0, 0x400) & 8) != 0, "All native instances must receive checked state.");
            }
            var activations = 0;
            void Activated(MenuNode node) { Check.That(node.Id == item.Id, "Native command identity."); activations++; }
            services.Menus.Activated += Activated;
            var nativeId = GetMenuItemID(GetSubMenu(GetMenu(firstWindow), 0), 0);
            SendMessageW(firstWindow, 0x111, nativeId, 0);
            dispatcher.Drain();
            Check.That(activations == 1 && !item.State.Checked, "WM_COMMAND must toggle the logical item.");
            Check.That((GetMenuState(GetSubMenu(GetMenu(secondWindow), 0), 0, 0x400) & 8) == 0, "WM_COMMAND must update the second window.");
            Check.That(dispatcher.FilterMessage(firstWindow, 0x100, 0x87, 0), "The automatically registered native accelerator table must consume F24.");
            dispatcher.Drain();
            Check.That(activations == 2 && item.State.Checked, "TranslateAccelerator must toggle the same item.");
            root.SetItems(submenu);
            first.Dispose();
            Check.That(GetMenu(firstWindow) == 0 && GetMenu(secondWindow) != 0, "Detaching one window must preserve the other menu.");
            using (var newOwner = new WindowsDesktopServices(dispatcher))
            {
                var newRoot = newOwner.Menus.CreateMenu();
                var newItem = newOwner.Menus.CreateItem(new() { Text = "New native owner" });
                newRoot.SetItems(newItem);
                using var newAttachment = newOwner.Menus.Attach(newRoot, new TestWindow(firstWindow));
                var newNativeId = GetMenuItemID(GetMenu(firstWindow), 0);
                Check.That(newNativeId != nativeId, "Native command IDs must not be reused across services.");
                var wrongActivations = 0;
                newOwner.Menus.Activated += _ => wrongActivations++;
                SendMessageW(firstWindow, 0x111, nativeId, 0);
                dispatcher.Drain();
                Check.That(wrongActivations == 0, "A stale command must not activate a different service's node.");
                Check.Throws<InvalidOperationException>(() => newOwner.Menus.Attach(newRoot, new TestWindow(secondWindow)));
            }
            submenu.Update(submenu.State with { Enabled = false });
            Check.That(!services.PreTranslateMessage(secondWindow, 0x100, 0x87, 0), "A disabled parent must suppress its native child accelerator.");
            submenu.Update(submenu.State with { Enabled = true });
            var replacement = services.Menus.CreateItem(new() { Text = "Replacement" });
            submenu.SetItems(replacement);
            Check.That(GetMenuItemID(GetSubMenu(GetMenu(secondWindow), 0), 0) != nativeId, "A replacement command must not reuse an old native ID.");
            SendMessageW(secondWindow, 0x111, nativeId, 0);
            dispatcher.Drain();
            Check.That(activations == 2, "A stale queued command ID must not activate its replacement.");
            submenu.SetItems(item);
            item.Update(item.State with { Enabled = false });
            Check.That((GetMenuState(GetSubMenu(GetMenu(secondWindow), 0), 0, 0x400) & 3) != 0, "Native disabled state must propagate.");
            Check.That(!services.PreTranslateMessage(secondWindow, 0x100, 0x87, 0), "Disabled native accelerator must be absent.");
            Check.That(DestroyWindow(secondWindow), "DestroyWindow must succeed.");
            secondWindow = 0;
            second.Dispose();
            services.Menus.Activated -= Activated;
        }
        finally
        {
            if (firstWindow != 0) DestroyWindow(firstWindow);
            if (secondWindow != 0) DestroyWindow(secondWindow);
        }
        var chord = new Shortcut(ShortcutKey.F24, ShortcutModifiers.Control | ShortcutModifiers.Alt | ShortcutModifiers.Shift);
        var batch = services.RegisterShortcuts(chord);
        var activation = 0;
        var releases = 0;
        batch[0].Activated += () => activation++;
        batch[0].Released += () => releases++;
        foreach (var modifier in new uint[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C })
            WindowsKeyboardHook.Process(0x101, new WindowsKeyboardEvent(modifier, 0, 0));
        WindowsKeyboardHook.Process(0x100, new WindowsKeyboardEvent(0xA0, 0x2A, 0));
        WindowsKeyboardHook.Process(0x100, new WindowsKeyboardEvent(0xA2, 0x1D, 0));
        WindowsKeyboardHook.Process(0x100, new WindowsKeyboardEvent(0xA4, 0x38, 0));
        WindowsKeyboardHook.Process(0x100, new WindowsKeyboardEvent(0x87, 0x76, 0x10));
        WindowsKeyboardHook.Process(0x100, new WindowsKeyboardEvent(0x87, 0x76, 0x10));
        SendMessageW(services.MessageWindow, 0x312, (nuint)batch[0].NativeId, 0);
        WindowsKeyboardHook.Process(0x101, new WindowsKeyboardEvent(0x87, 0x77, 0x10));
        WindowsKeyboardHook.Process(0x101, new WindowsKeyboardEvent(0xA2, 0x1D, 0));
        WindowsKeyboardHook.Process(0x101, new WindowsKeyboardEvent(0x87, 0x76, 0x10));
        WindowsKeyboardHook.Process(0x101, new WindowsKeyboardEvent(0xA0, 0x2A, 0));
        WindowsKeyboardHook.Process(0x101, new WindowsKeyboardEvent(0xA4, 0x38, 0));
        dispatcher.Drain();
        Check.That(activation == 1 && releases == 1, "Native-hook state must preserve one press/release, suppress repeats and match the exact scan identity.");
        using (var competitor = new WindowsDesktopServices(dispatcher))
        {
            var temporary = new Shortcut(ShortcutKey.F23, chord.Modifiers);
            Check.Throws<System.ComponentModel.Win32Exception>(() => competitor.RegisterShortcuts(temporary, chord));
            using var reclaimed = services.RegisterShortcuts(temporary)[0];
        }
        batch[0].Dispose();
        batch[0].Dispose();
        Check.That(batch[0].Completion.IsCompletedSuccessfully, "Unregistering the native lease must terminate its completion.");
        uint staleTrayId = 0;
        if (shell)
        {
            using var tray = services.CreateTrayIcon("NetWiv service test");
            staleTrayId = tray.NativeId;
            tray.Update("NetWiv service test updated", root);
            Check.Throws<NotSupportedException>(() => item.Update(item.State with { Action = MenuAction.CloseWindow }));
            Check.That(item.State.Action == MenuAction.None, "A tray role preparation failure must preserve the shared graph.");
            tray.SetIconFile(null);
            tray.SetIcon(new PixelBuffer(2, 1, [255, 0, 0, 255, 0, 0, 255, 128]));
            tray.SetVisible(false);
            Check.That(tray.GetRectangle() is null, "A hidden tray icon has no shell rectangle.");
            tray.SetVisible(true);
            WindowsTrayTests.RunNative(services, tray, dispatcher);
            WindowsTrayTests.RunReclamation(services, tray, dispatcher);
            var lost = new NotifyData { Size = (uint)Marshal.SizeOf<NotifyData>(), Window = services.MessageWindow, Id = tray.NativeId };
            Check.That(Shell_NotifyIconW(2, ref lost), "Simulated shell loss removes only the test icon.");
            var recoveryErrors = 0;
            tray.ShellError += _ => recoveryErrors++;
            SendMessageW(services.MessageWindow, services.TaskbarCreatedMessage, 0, 0);
            dispatcher.Drain();
            Check.That(recoveryErrors == 0 && tray.Registered && tray.DesiredVisible, "TaskbarCreated must restore desired icons and Version 4 after simulated shell loss.");
            tray.Update("NetWiv service recovery complete");
        }
        services.Dispose();
        if (shell) WindowsTrayTests.RunShutdown(dispatcher, staleTrayId);
        Check.That(dispatcher.FilterCount == 0, "Disposing every service must remove its native filter subscriptions.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct NotifyData
    {
        public uint Size; public nint Window; public uint Id; public uint Flags; public uint Message; public nint Icon;
        public fixed char Tip[128]; public uint State; public uint Mask; public fixed char Info[256]; public uint Version;
        public fixed char Title[64]; public uint InfoFlags; public Guid Guid; public nint Balloon;
    }
    [LibraryImport("user32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint ex, string @class, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32")] private static partial nint GetMenu(nint window);
    [LibraryImport("user32")] private static partial nint GetSubMenu(nint menu, int position);
    [LibraryImport("user32")] private static partial int GetMenuItemCount(nint menu);
    [LibraryImport("user32")] private static partial uint GetMenuState(nint menu, uint item, uint flags);
    [LibraryImport("user32")] private static partial uint GetMenuItemID(nint menu, int position);
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("shell32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool Shell_NotifyIconW(uint operation, ref NotifyData data);
}
