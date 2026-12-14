using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class MacTrayInteractionSmoke
{
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [System.Runtime.InteropServices.LibraryImport(CoreFoundation)] private static partial nint CFRunLoopGetMain();
    [System.Runtime.InteropServices.LibraryImport(CoreFoundation)] private static partial nint CFRunLoopCopyCurrentMode(nint loop);
    [System.Runtime.InteropServices.LibraryImport(CoreFoundation)] private static partial void CFRelease(nint value);
    [System.Runtime.InteropServices.LibraryImport(CoreFoundation)] private static unsafe partial byte CFStringGetCString(nint text, byte* buffer, nint size, uint encoding);
    private static unsafe bool IsTracking()
    {
        var mode = CFRunLoopCopyCurrentMode(CFRunLoopGetMain());
        if (mode == 0) return false;
        try
        {
            byte* buffer = stackalloc byte[128];
            return CFStringGetCString(mode, buffer, 128, 0x08000100) != 0 &&
                System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)buffer) == "NSEventTrackingRunLoopMode";
        }
        finally { CFRelease(mode); }
    }

    internal static async Task RunAsync(IUiDispatcher dispatcher, MacDesktopServices services, PixelBuffer icon)
    {
        var events = new HashSet<(TrayPointerEventKind, TrayPointerButton, TrayPointerButtonState)>();
        var tracked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var required = new[] {
            (TrayPointerEventKind.Enter, TrayPointerButton.None, TrayPointerButtonState.None),
            (TrayPointerEventKind.Move, TrayPointerButton.None, TrayPointerButtonState.None),
            (TrayPointerEventKind.Leave, TrayPointerButton.None, TrayPointerButtonState.None),
            (TrayPointerEventKind.Click, TrayPointerButton.Left, TrayPointerButtonState.Pressed),
            (TrayPointerEventKind.Click, TrayPointerButton.Left, TrayPointerButtonState.Released),
            (TrayPointerEventKind.DoubleClick, TrayPointerButton.Left, TrayPointerButtonState.Released),
            (TrayPointerEventKind.Click, TrayPointerButton.Right, TrayPointerButtonState.Pressed),
            (TrayPointerEventKind.Click, TrayPointerButton.Right, TrayPointerButtonState.Released),
            (TrayPointerEventKind.Click, TrayPointerButton.Middle, TrayPointerButtonState.Pressed),
            (TrayPointerEventKind.Click, TrayPointerButton.Middle, TrayPointerButtonState.Released) };
        Action<MenuNode>? activation = null;
        var tray = await dispatcher.InvokeAsync(() =>
        {
            var root = services.Menus.CreateMenu();
            var finish = services.Menus.CreateItem(new MenuItemOptions { Text = "Finish synthetic menu phase" });
            root.SetItems(finish);
            activation = node => { if (ReferenceEquals(node, finish)) selected.TrySetResult(); };
            services.Menus.Activated += activation;
            var created = (IInteractiveDesktopTrayIcon)services.CreateTrayIcon(new TrayIconOptions
                { Icon = icon, Tooltip = "Synthetic tray interaction", Menu = root, MenuPolicy = TrayMenuPolicy.None });
            created.PointerEvent += pointer =>
            {
                if (pointer.Rectangle is not { Size.Width: > 0, Size.Height: > 0 })
                { tracked.TrySetException(new InvalidOperationException("A native tray event lacks its ingress rectangle.")); return; }
                events.Add((pointer.Kind, pointer.Button, pointer.State));
                if (required.All(events.Contains)) tracked.TrySetResult();
            };
            return created;
        });
        try
        {
            Console.WriteLine("Synthetic tray fixture: move into/out of the icon; single/double left-click, right-click and middle-click it. Menus are initially disabled.");
            await tracked.Task.WaitAsync(TimeSpan.FromSeconds(60));
            foreach (var policy in new[] { TrayMenuPolicy.ContextOnly, TrayMenuPolicy.PrimaryAndContext })
            {
                await dispatcher.InvokeAsync(() => { selected = new(TaskCreationOptions.RunContinuationsAsynchronously); tray.SetMenuPolicy(policy); return true; });
                Console.WriteLine(policy == TrayMenuPolicy.ContextOnly ? "Right-click the synthetic icon and choose its menu item." : "Left-click the synthetic icon and choose its menu item.");
                await selected.Task.WaitAsync(TimeSpan.FromSeconds(60));
            }
        }
        finally
        {
            await dispatcher.InvokeSystemAsync(() => { services.Menus.Activated -= activation; tray.Dispose(); return true; });
        }
        Console.WriteLine("PASS: native synthetic status pointer events and requested context/primary menu behavior.");
        await CheckPopupDisposalAsync(dispatcher, icon);
    }

    private static async Task CheckPopupDisposalAsync(IUiDispatcher dispatcher, PixelBuffer icon)
    {
        var disposing = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = await dispatcher.InvokeAsync(() =>
        {
            var owner = new MacDesktopServices(dispatcher);
            var root = owner.Menus.CreateMenu();
            root.SetItems(owner.Menus.CreateItem(new MenuItemOptions { Text = "Leave this menu open" }));
            var tray = (IInteractiveDesktopTrayIcon)owner.CreateTrayIcon(new TrayIconOptions
                { Icon = icon, Tooltip = "Synthetic menu disposal", Menu = root });
            tray.PointerEvent += pointer =>
            {
                if (pointer.Kind != TrayPointerEventKind.ContextMenu || disposing.Task.IsCompleted) return;
                disposing.TrySetResult(Task.Run(async () =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    while (!IsTracking()) await Task.Delay(10, timeout.Token);
                    await owner.DisposeAsync();
                }));
            };
            return owner;
        });
        try
        {
            Console.WriteLine("Right-click the synthetic menu-disposal icon and leave its menu open; worker disposal must dismiss it automatically.");
            var disposal = await disposing.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await disposal.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { await services.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
        Console.WriteLine("PASS: native status-menu worker disposal completed without manual dismissal.");
    }
}
