using NetWiv.Desktop;

internal static partial class Program
{
    private static async Task CheckTitleBarOverlay(DesktopWindow window)
    {
        var before = await window.GetSnapshotAsync();
        await window.SetTitleBarStyleAsync(WindowTitleBarStyle.Overlay);
        var overlay = await window.GetSnapshotAsync();
        var handle = ((INativeWindowHandle)window.Host).Handle;
        if ((SmokeNative.GetWindowLongPtr(handle, -16).ToInt64() & 0x80000) != 0)
            throw new InvalidOperationException("Native buttons overlap the application-owned caption.");
        if (!overlay.Decorated || overlay.ClientSize.Height <= before.ClientSize.Height || overlay.OuterSize != before.OuterSize)
            throw new InvalidOperationException("Overlay did not extend the client into the title bar.");
        await window.SetSizeAsync(new LogicalSize(610, 390));
        if (Math.Abs((await window.GetSnapshotAsync()).ClientSize.Height - 390) > 1 / overlay.ScaleFactor)
            throw new InvalidOperationException("Overlay did not preserve the requested logical height.");
        await window.SetTitleBarStyleAsync(WindowTitleBarStyle.Default);
        if ((SmokeNative.GetWindowLongPtr(handle, -16).ToInt64() & 0x80000) == 0 ||
            (await window.GetSnapshotAsync()).ClientSize.Height >= 390)
            throw new InvalidOperationException("Default frame did not reclaim the title bar.");
        await window.SetSizeAsync(before.ClientSize);
    }

    private static async Task VerifyWindowFeaturesAsync(DesktopWindow window)
    {
        int changes = 0;
        using IDisposable subscription = window.Subscribe(_ => Interlocked.Increment(ref changes));
        WindowSnapshot initial = await window.GetSnapshotAsync();
        if (Math.Abs(initial.ClientSize.Width - 640) > 1 / initial.ScaleFactor || Math.Abs(initial.ClientSize.Height - 480) > 1 / initial.ScaleFactor)
            throw new InvalidOperationException("Initial logical client size did not reach the OS.");
        await window.SetSizeAsync(new LogicalSize(641.5, 481.5));
        WindowSnapshot resized = await window.GetSnapshotAsync();
        if (Math.Abs(resized.ClientSize.Width - 641.5) > 1 / resized.ScaleFactor) throw new InvalidOperationException("Fractional DPI conversion failed.");
        await window.SetPositionAsync(new PhysicalPoint(120, 100));
        if ((await window.GetSnapshotAsync()).Position != new PhysicalPoint(120, 100)) throw new InvalidOperationException("Native physical position differs.");
        await window.SetSizeConstraintsAsync(new WindowSizeConstraints(new LogicalSize(320, 240), new LogicalSize(900, 700)));
        await window.SetSizeAsync(new LogicalSize(100, 100));
        WindowSnapshot constrained = await window.GetSnapshotAsync();
        if (Math.Abs(constrained.ClientSize.Width - 320) > 1 / constrained.ScaleFactor) throw new InvalidOperationException("Minimum client constraint was not applied.");
        await window.SetStateAsync(WindowState.Maximized);
        WindowSnapshot maximizedConstrained = await window.GetSnapshotAsync();
        if (maximizedConstrained.ClientSize.Width > 900 + 1 / maximizedConstrained.ScaleFactor || maximizedConstrained.ClientSize.Height > 700 + 1 / maximizedConstrained.ScaleFactor)
            throw new InvalidOperationException("Maximized geometry exceeded the maximum client constraint.");
        await window.SetStateAsync(WindowState.Normal);
        await window.SetSizeAsync(new LogicalSize(850, 650));
        await window.SetStateAsync(WindowState.Fullscreen);
        await window.SetSizeConstraintsAsync(new WindowSizeConstraints(new LogicalSize(320, 240), new LogicalSize(700, 500)));
        await window.SetStateAsync(WindowState.Normal);
        WindowSnapshot restoredConstrained = await window.GetSnapshotAsync();
        if (restoredConstrained.ClientSize.Width > 700 + 1 / restoredConstrained.ScaleFactor || restoredConstrained.ClientSize.Height > 500 + 1 / restoredConstrained.ScaleFactor)
            throw new InvalidOperationException("Fullscreen restore ignored constraints changed while fullscreen.");
        await window.SetSizeConstraintsAsync(new WindowSizeConstraints());
        await window.SetDecorationsAsync(false);
        if ((await window.GetSnapshotAsync()).Decorated) throw new InvalidOperationException("Decorations remained enabled.");
        await window.SetDecorationsAsync(true);
        await window.SetResizableAsync(false);
        if ((await window.GetSnapshotAsync()).Resizable) throw new InvalidOperationException("Resizable style remained enabled.");
        await window.SetResizableAsync(true);
        await window.SetAlwaysOnTopAsync(true);
        if (!(await window.GetSnapshotAsync()).AlwaysOnTop) throw new InvalidOperationException("Topmost style was not applied.");
        await window.SetAlwaysOnTopAsync(false);
        await window.SetEnabledAsync(false);
        if ((await window.GetSnapshotAsync()).Enabled) throw new InvalidOperationException("Disabled state was not applied.");
        await window.SetEnabledAsync(true);
        await window.SetVisibleAsync(false);
        if ((await window.GetSnapshotAsync()).Visible) throw new InvalidOperationException("The window did not hide.");
        await window.SetVisibleAsync(true);
        foreach (WindowState state in new[] { WindowState.Maximized, WindowState.Minimized, WindowState.Normal, WindowState.Fullscreen, WindowState.Normal })
        {
            await window.SetStateAsync(state);
            WindowState actual = (await window.GetSnapshotAsync()).State;
            if (actual != state) throw new InvalidOperationException($"Native window state was {actual} after applying {state}.");
        }
        await window.CenterAsync();
        await CheckTitleBarOverlay(window);
        await window.SetTitleBarStyleAsync(WindowTitleBarStyle.Hidden);
        if ((await window.GetSnapshotAsync()).Decorated) throw new InvalidOperationException("Hidden title bar retained decorations.");
        await window.SetTitleBarStyleAsync(WindowTitleBarStyle.Default);
        await window.SetHitTestVisibleAsync(false);
        if ((SmokeNative.GetWindowLongPtr(((INativeWindowHandle)window.Host).Handle, -20).ToInt64() & 0x20) == 0) throw new InvalidOperationException("Mouse pass-through style was not applied.");
        await window.SetHitTestVisibleAsync(true);
        WindowInteractionCapabilities interactions = await window.GetInteractionCapabilitiesAsync();
        if (interactions.HasFlag(WindowInteractionCapabilities.CursorIcon)) await window.SetCursorAsync(CursorIcon.Text);
        else
        {
            try { await window.SetCursorAsync(CursorIcon.Text); throw new InvalidOperationException("Unsupported native cursor override was accepted."); }
            catch (NotSupportedException) { }
        }
        if (interactions.HasFlag(WindowInteractionCapabilities.CursorVisibility))
        {
            await window.SetCursorVisibleAsync(false);
            await window.SetCursorVisibleAsync(true);
        }
        else
        {
            try { await window.SetCursorVisibleAsync(false); throw new InvalidOperationException("Unsupported native cursor visibility was accepted."); }
            catch (NotSupportedException) { }
        }
        if (interactions.HasFlag(WindowInteractionCapabilities.CursorIcon)) await window.SetCursorAsync(CursorIcon.Default);
        await window.SetCursorGrabAsync(CursorGrabMode.None);
        await window.SetAttentionAsync(UserAttentionKind.Informational, false);
        foreach (TaskbarProgressState state in Enum.GetValues<TaskbarProgressState>()) await window.SetTaskbarProgressAsync(new TaskbarProgress(state, 0.5));
        await window.SetTaskbarProgressAsync(new TaskbarProgress(TaskbarProgressState.None));
        await window.WebView.SetBackgroundColorAsync(new RgbaColor(24, 36, 48));
        await window.WebView.SetUserAgentAsync("NetWiv-Dynamic-Smoke/1.0");
        await window.WebView.SetUserAgentAsync(null);
        if (((await window.GetCapabilitiesAsync()) & WindowCapabilities.Effects) != 0)
        {
            await window.SetEffectsAsync(WindowEffect.Mica);
            await window.SetEffectsAsync(WindowEffect.Acrylic);
            await window.SetEffectsAsync(WindowEffect.None);
        }
        await window.WebView.SetZoomAsync(1.25);
        if (Math.Abs((await window.WebView.GetSnapshotAsync()).ZoomFactor - 1.25) > 0.0001) throw new InvalidOperationException("WebView zoom was not applied.");
        await window.WebView.SetZoomAsync(1);
        if ((await window.WebView.GetSnapshotAsync()).DevToolsOpen is not null) throw new InvalidOperationException("Unknown DevTools state must remain unknown.");
        try { await window.WebView.SetDevToolsAsync(false); throw new InvalidOperationException("Unsupported DevTools close was accepted."); }
        catch (NotSupportedException) { }
        await window.SetBoundsAsync(640, 480);
        await window.Dispatcher.InvokeAsync(() => true);
        if (changes == 0) throw new InvalidOperationException("Native window changes were not delivered.");
    }
}
