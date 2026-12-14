using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class WindowsTrayTests
{
    internal static void RunState()
    {
        var state = new WindowsTrayVisibility();
        var adds = 0;
        state.SetVisible(true, () => adds++, () => { });
        state.Registered = false; // A shell restart invalidates the old registration, preserving intent.
        Check.Throws<IOException>(() => state.SetVisible(true, () => throw new IOException("Synthetic shell unavailable."), () => { }));
        Check.That(state.Desired && !state.Registered, "A failed shell recovery must preserve desired visibility and permit retry.");
        state.SetVisible(true, () => adds++, () => { });
        Check.That(adds == 2 && state.Registered, "Showing an already desired icon must reacquire a missing registration.");
        Check.Throws<IOException>(() => state.SetVisible(false, () => { }, () => throw new IOException("Synthetic shell unavailable.")));
        Check.That(state.Desired && state.Registered, "A failed native hide must preserve the live lease for retry.");
        state.SetVisible(false, () => { }, () => { });
        Check.That(!state.Desired && !state.Registered, "Successful hide clears intent and registration.");
        var decoded = WindowsDesktopServices.DecodeTrayMessage(PackPoint(-321, -654), PackEvent(0xABCD, 0x201));
        Check.That(decoded == (0xABCDu, 0x201u, new PhysicalPoint(-321, -654)), "Version 4 must decode event, 16-bit ID and signed screen coordinates independently.");
    }

    internal static void RunNative(WindowsDesktopServices services, WindowsTrayIcon tray, TestDispatcher dispatcher)
    {
        Check.That(tray is IInteractiveDesktopTrayIcon && tray.InteractionCapabilities is { PointerButtons: true, PointerTracking: true, KeyboardActivation: true },
            "Windows advertises only implemented optional interactions.");
        tray.SetMenuPolicy(TrayMenuPolicy.None);
        Check.Throws<ArgumentOutOfRangeException>(() => tray.SetMenuPolicy((TrayMenuPolicy)99));
        var events = new List<TrayPointerEvent>();
        var activations = new List<TrayActivation>();
        tray.PointerEvent += events.Add;
        tray.Activated += activations.Add;
        foreach (var code in new uint[] { 0x201, 0x202, 0x204, 0x205, 0x207, 0x208, 0x203, 0x400, 0x401, 0x7B })
            Send(services, tray, code, new(-321, -654));
        dispatcher.Drain();
        Check.That(events.Take(6).Select(e => (e.Button, e.State)).SequenceEqual(new[]
        {
            (TrayPointerButton.Left, TrayPointerButtonState.Pressed), (TrayPointerButton.Left, TrayPointerButtonState.Released),
            (TrayPointerButton.Right, TrayPointerButtonState.Pressed), (TrayPointerButton.Right, TrayPointerButtonState.Released),
            (TrayPointerButton.Middle, TrayPointerButtonState.Pressed), (TrayPointerButton.Middle, TrayPointerButtonState.Released)
        }) && events.Take(7).All(e => e.Position == new PhysicalPoint(-321, -654)), "Captured native events preserve exact buttons, states and signed coordinates.");
        Check.That(activations.SequenceEqual(new[] { TrayActivation.DoubleClick, TrayActivation.LeftClick, TrayActivation.LeftClick, TrayActivation.RightClick }),
            "Raw releases must not duplicate Version 4 activation; keyboard/context requests retain the legacy event.");
        Check.That(events.Any(e => e.Kind == TrayPointerEventKind.KeyboardActivate) && events.Any(e => e.Kind == TrayPointerEventKind.ContextMenu),
            "Keyboard activation and native context-menu requests must be delivered even with automatic menus disabled.");
        var count = activations.Count;
        Send(services, tray, 0x400, new(1, 2));
        tray.SetVisible(false); tray.SetVisible(true);
        dispatcher.Drain();
        Check.That(activations.Count == count, "A queued event from an old registration must not activate a hidden and restored icon.");
        events.Clear();
        Send(services, tray, 0x200, new(-321, -654));
        dispatcher.Drain();
        services.UpdateTrayPointer(tray, tray.TrackingGeneration, new(-1, -1), new(new(10, 10), new(16, 16)));
        Check.That(events.Select(e => e.Kind).SequenceEqual(new[] { TrayPointerEventKind.Enter, TrayPointerEventKind.Move, TrayPointerEventKind.Leave }),
            "Pointer tracking emits one enter and a leave when the pointer exits its rectangle.");
        tray.PointerEvent -= events.Add;
        tray.Activated -= activations.Add;
        var menu = services.Menus.CreateMenu();
        var item = services.Menus.CreateItem(new() { Text = "Owned popup selection" });
        menu.SetItems(item);
        var selected = 0;
        void Selected(MenuNode node) { if (ReferenceEquals(node, item)) selected++; }
        services.Menus.Activated += Selected;
        tray.Update("NetWiv owned popup fixture", menu);
        foreach (var policy in new[] { TrayMenuPolicy.PrimaryAndContext, TrayMenuPolicy.ContextOnly })
        {
            tray.SetMenuPolicy(policy);
            using var automation = new TrayMenuAutomation(services.MessageWindow, true, () =>
                SendMessageW(services.MessageWindow, WindowsDesktopServices.NativeTrayCancelMessage,
                    services.NativeBrokerIdentity == 1 ? 2u : services.NativeBrokerIdentity - 1, 0));
            Send(services, tray, policy == TrayMenuPolicy.PrimaryAndContext ? 0x400u : 0x7Bu, new(-321, -654));
            dispatcher.Drain();
            Check.That(automation.Observed, "The requested policy must open a native menu owned by the fixture broker.");
        }
        Check.That(selected == 2, "Both primary and context policies must return the selected native popup command.");
        tray.SetMenuPolicy(TrayMenuPolicy.None);
        using (var automation = new TrayMenuAutomation(services.MessageWindow, false))
        {
            Send(services, tray, 0x400, new(0, 0));
            Send(services, tray, 0x7B, new(0, 0));
            dispatcher.Drain();
            Check.That(!automation.Observed && selected == 2, "Event-only policy must suppress automatic native menus.");
        }
        services.Menus.Activated -= Selected;
        using var disposable = services.CreateTrayIcon("NetWiv callback disposal fixture", menuPolicy: TrayMenuPolicy.None);
        var afterDisposal = 0;
        disposable.PointerEvent += _ => disposable.Dispose();
        disposable.Activated += _ => afterDisposal++;
        Send(services, disposable, 0x201, new(0, 0));
        Send(services, disposable, 0x400, new(0, 0));
        dispatcher.Drain();
        Check.That(disposable.Disposed && afterDisposal == 0, "Disposal from a native callback must suppress queued later activation.");
    }

    private static void Send(WindowsDesktopServices services, WindowsTrayIcon tray, uint code, PhysicalPoint point) =>
        SendMessageW(services.MessageWindow, WindowsDesktopServices.NativeTrayMessage, PackPoint(point.X, point.Y), PackEvent(tray.NativeId, code));
    private static nuint PackPoint(int x, int y) => (uint)(ushort)x | ((nuint)(ushort)y << 16);
    private static nint PackEvent(uint id, uint code) => unchecked((nint)(int)((id << 16) | code));
    [LibraryImport("user32")] private static partial nint SendMessageW(nint window, uint message, nuint wParam, nint lParam);

    internal static void RunShutdown(TestDispatcher dispatcher, uint staleTrayId)
    {
        using var services = new WindowsDesktopServices(dispatcher);
        var menu = services.Menus.CreateMenu();
        menu.SetItems(services.Menus.CreateItem(new() { Text = "Owned shutdown fixture" }));
        using var tray = services.CreateTrayIcon("NetWiv popup shutdown fixture", menu: menu, menuPolicy: TrayMenuPolicy.PrimaryAndContext);
        Check.That(tray.NativeId != staleTrayId, "Native tray callback IDs must not be reused across services with potentially recycled broker HWNDs.");
        var activations = 0;
        tray.Activated += _ => activations++;
        SendMessageW(services.MessageWindow, WindowsDesktopServices.NativeTrayMessage, PackPoint(0, 0), PackEvent(staleTrayId, 0x400));
        dispatcher.Drain();
        Check.That(activations == 0, "A stale callback from a disposed service must not activate the replacement tray icon.");
        Task? disposal = null;
        using var automation = new TrayMenuAutomation(services.MessageWindow, false,
            () => Volatile.Write(ref disposal, services.DisposeAsync().AsTask()));
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        Send(services, tray, 0x400, new(1, 1));
        dispatcher.Drain();
        while (Volatile.Read(ref disposal) is not { IsCompleted: true } && !automation.ForcedCancellation && elapsed.Elapsed < TimeSpan.FromSeconds(30))
        { dispatcher.Drain(); Thread.Yield(); }
        Check.That(automation.Observed && !automation.ForcedCancellation && disposal is { IsCompletedSuccessfully: true },
            "Background DisposeAsync must cancel the exact owned native popup before dispatcher teardown, without the fixture's fallback cancellation.");
        Check.That(tray.Disposed && dispatcher.FilterCount == 0, "Popup shutdown must release tray and filter ownership.");
    }

    internal static void RunReclamation(WindowsDesktopServices services, WindowsTrayIcon tray, TestDispatcher dispatcher)
    {
        var old = services.Menus.CreateMenu();
        var retiredItem = services.Menus.CreateItem(new() { Text = "Retired popup selection" }); old.SetItems(retiredItem);
        var replacement = services.Menus.CreateMenu();
        var current = services.Menus.CreateItem(new() { Text = "Replacement selection" }); replacement.SetItems(current);
        tray.Update("Owned reclamation fixture", old); tray.SetMenuPolicy(TrayMenuPolicy.PrimaryAndContext);
        Check.Throws<InvalidOperationException>(() => services.Menus.TryReleaseDetached(old, retiredItem));
        var retiredEvents = 0;
        var released = false;
        void Activated(MenuNode node) { if (ReferenceEquals(node, retiredItem)) retiredEvents++; }
        services.Menus.Activated += Activated;
        try
        {
            using var mutation = new NativeMenuMutation(services.MessageWindow, () =>
            {
                tray.Update("Owned replacement fixture", replacement);
                old.SetItems();
                Check.That(!services.Menus.TryReleaseDetached(old, retiredItem), "The actual open popup must retain its old snapshot after tray replacement and graph mutation.");
                dispatcher.Post(() => { services.Menus.ReleaseDetached(old, retiredItem); released = true; });
            });
            using var automation = new TrayMenuAutomation(services.MessageWindow, true, mutation.Post);
            Send(services, tray, 0x400, new(1, 1)); dispatcher.Drain();
            Check.That(automation.Observed && mutation.Error is null && released && retiredEvents == 0,
                "Native popup completion must unpin its old graph before queued reclamation, and stale activation must not reach the released node.");
            Check.Throws<InvalidOperationException>(() => services.Menus.TryReleaseDetached(replacement, current));
            tray.Update("Owned reclamation complete");
            Check.That(services.Menus.TryReleaseDetached(replacement, current), "Removing the live tray menu must release its logical root reference.");
        }
        finally { services.Menus.Activated -= Activated; }
    }
}
