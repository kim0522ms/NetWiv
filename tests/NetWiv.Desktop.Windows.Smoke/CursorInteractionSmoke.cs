using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;
using NetWiv.Desktop.Windows.Interop;

internal static partial class Program
{
    private static void RunCursorInteractionScenario()
    {
        var reports = Channel.CreateUnbounded<string>();
        var backend = new WindowsDesktopBackend();
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        builder.Endpoints.Add("cursor-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { reports.Writer.TryWrite(value); return ValueTask.FromResult(value); });
        builder.Permissions.AllowLocal("cursor-report");
        using DesktopApplication app = builder.Build();
        Task startupTask = Task.CompletedTask;
        try { app.Run(session => new ValueTask(startupTask = Exercise(session))); }
        finally { startupTask.GetAwaiter().GetResult(); }

        async Task Exercise(DesktopSession session)
        {
            var original = await session.Dispatcher.InvokeAsync(NativeDragFixture.CaptureCursorInteractionState);
            List<nint> owned = [];
            string nativeFiles = Path.Combine(Path.GetTempPath(), "netwiv-cursor-file-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(nativeFiles);
            string[] paths = [Path.Combine(nativeFiles, "synthetic.txt")];
            File.WriteAllText(paths[0], "Synthetic cursor drag fixture.");
            try
            {
                nint sharedArrow = await session.Dispatcher.InvokeAsync(() => NativeMethods.LoadCursor(0, 32512));
                DesktopWindow windowed = await session.CreateWindowAsync(new() { Id = "cursor-interaction-windowed", Width = 650, Height = 450 }, Page("cursor-windowed", composition: false));
                owned.Add(((INativeWindowHandle)windowed.Host).Handle);
                await ReadInputReport(reports.Reader, "ready:cursor-windowed");
                await Activate(windowed);
                var windowedCapabilities = await windowed.GetInteractionCapabilitiesAsync();
                if ((windowedCapabilities & (WindowInteractionCapabilities.CursorIcon | WindowInteractionCapabilities.CursorVisibility)) != 0)
                    throw new InvalidOperationException("A browser-process windowed surface advertises native cursor overrides.");
                await Unsupported(() => windowed.SetCursorAsync(CursorIcon.Grab));
                await Unsupported(() => windowed.SetCursorVisibleAsync(false));
                await Unsupported(() => ((IWindowInteractionHost)windowed.Host).SetCursorAsync(CursorIcon.Grabbing));
                await Hover(windowed, windowed.WebView, "windowed-uncontrolled", CursorIcon.Crosshair, windowed: true);
                await windowed.CloseAsync();
                DesktopWindow main = await session.CreateWindowAsync(new() { Id = "cursor-interaction-main", Width = 650, Height = 450 }, Page("cursor-main"));
                owned.Add(((INativeWindowHandle)main.Host).Handle);
                await ReadInputReport(reports.Reader, "ready:cursor-main");
                await Activate(main);
                if ((await main.GetInteractionCapabilitiesAsync() & (WindowInteractionCapabilities.CursorIcon | WindowInteractionCapabilities.CursorVisibility)) !=
                    (WindowInteractionCapabilities.CursorIcon | WindowInteractionCapabilities.CursorVisibility)) throw new InvalidOperationException("Composition native cursor capabilities are missing.");
                await main.SetCursorAsync(CursorIcon.Grab);
                await Hover(main, main.WebView, "main-grab", CursorIcon.Grab);
                await main.SetCursorVisibleAsync(false);
                await Hover(main, main.WebView, "main-hidden", CursorIcon.Grab, hidden: true);
                await main.SetCursorVisibleAsync(true);
                await Hover(main, main.WebView, "main-visible", CursorIcon.Grab);
                await main.SetCursorAsync(CursorIcon.Grabbing);
                await Hover(main, main.WebView, "main-grabbing", CursorIcon.Grabbing);
                await main.SetCursorAsync(CursorIcon.Default);
                await Hover(main, main.WebView, "main-default", CursorIcon.Default);
                await main.SetCursorAsync(CursorIcon.Grab);
                await main.WebView.NavigateAsync(new Uri(session.LocalAssetBase, "cursor-navigated.html"));
                await ReadInputReport(reports.Reader, "ready:cursor-navigated");
                await Hover(main, main.WebView, "main-navigation", CursorIcon.Grab);

                DesktopWebView child = await main.CreateWebViewAsync("cursor-interaction-child", Page("cursor-child"), new(20, 20, 250, 180));
                await ReadInputReport(reports.Reader, "ready:cursor-child");
                await Hover(main, child, "child-inherits", CursorIcon.Grab);
                var drops = Channel.CreateUnbounded<FileDragEvent>();
                child.FileDrag += value => drops.Writer.TryWrite(value);
                nint childHandle = ((INativeWindowHandle)child.Host).Handle;
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(childHandle, paths));
                await AssertNativeDrop(drops.Reader, paths, FileDragKind.Dropped);
                await Hover(main, child, "child-after-native-drop", CursorIcon.Grab);
                DesktopWindow destination = await session.CreateWindowAsync(new() { Id = "cursor-interaction-destination", InitiallyFocused = false, Width = 600, Height = 430 }, Page("cursor-destination"));
                owned.Add(((INativeWindowHandle)destination.Host).Handle);
                await ReadInputReport(reports.Reader, "ready:cursor-destination");
                await destination.SetCursorAsync(CursorIcon.Grabbing);
                await child.ReparentAsync(destination, new(20, 20, 250, 180));
                await Activate(destination);
                await Hover(destination, child, "child-reparent", CursorIcon.Grabbing);
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(childHandle, paths));
                await AssertNativeDrop(drops.Reader, paths, FileDragKind.Dropped);
                await Hover(destination, child, "reparent-after-native-drop", CursorIcon.Grabbing);
                await main.CloseAsync();
                await Hover(destination, child, "source-closed", CursorIcon.Grabbing);
                await child.NavigateAsync(new Uri(session.LocalAssetBase, "cursor-child-navigated.html"));
                await ReadInputReport(reports.Reader, "ready:cursor-child-navigated");
                await Hover(destination, child, "child-navigation", CursorIcon.Grabbing);
                await child.CloseAsync();
                await Hover(destination, destination.WebView, "child-closed", CursorIcon.Grabbing);
                await destination.SetCursorAsync(CursorIcon.Default);
                await Hover(destination, destination.WebView, "destination-default", CursorIcon.Default);
                await destination.CloseAsync();
                AssertLiveCursor(sharedArrow);
                if (await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0) throw new InvalidOperationException("Cursor interaction retained a closed native owner.");

                async Task Activate(DesktopWindow window)
                {
                    nint handle = ((INativeWindowHandle)window.Host).Handle;
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.ActivateOwnedWindow(handle));
                    await window.FocusAsync();
                    await CheckForeground(session, handle, "cursor fixture activation");
                }

                async Task Hover(DesktopWindow window, DesktopWebView view, string stage, CursorIcon icon, bool windowed = false, bool hidden = false)
                {
                    nint root = ((INativeWindowHandle)window.Host).Handle, target = ((INativeWindowHandle)view.Host).Handle;
                    await CheckForeground(session, root, "cursor " + stage);
                    CursorShape expected = await session.Dispatcher.InvokeAsync(() =>
                    {
                        if (icon is CursorIcon.Default or CursorIcon.Crosshair) return ReadCursorShape(icon == CursorIcon.Default ? sharedArrow : NativeMethods.LoadCursor(0, 32515));
                        using var cursor = WindowsCursor.Create(icon, NativeMethods.GetDpiForWindow(root));
                        return ReadCursorShape(cursor.Value);
                    });
                    // ExecuteScript admission does not wait for JavaScript execution. Confirm
                    // the listener is installed in this document before injecting real input.
                    // Require the correct native state on two independently acknowledged
                    // pointer moves. Repeated samples of one move cannot prove persistence.
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    foreach (string probe in new[] { stage, stage + "-again" })
                    {
                        await view.EvaluateAsync("document.addEventListener('pointermove',e=>{if(!e.isTrusted)throw Error('Untrusted cursor ingress');void window.cursorReport('hover:" + probe + "');},{once:true});void window.cursorReport('armed:" + probe + "');");
                        await ReadInputReport(reports.Reader, "armed:" + probe);
                        await NativeDragFixture.OnSourceThread(() => NativeDragFixture.HoverCursorInteraction(root, target, original, windowed));
                        await ReadInputReport(reports.Reader, "hover:" + probe);
                        while (true)
                        {
                            await CheckForeground(session, root, "cursor readback " + probe);
                            bool matches = hidden ? !await session.Dispatcher.InvokeAsync(() => NativeDragFixture.CursorInteractionVisible(root, target, windowed))
                                : SameCursorShape(expected, await session.Dispatcher.InvokeAsync(() => ReadCursorShape(NativeDragFixture.CursorInteractionCurrent(root, target, windowed))));
                            if (matches) break;
                            await Task.Delay(25, deadline.Token);
                        }
                    }
                    Console.WriteLine("PASS: cursor hover " + stage);
                }
                static async Task Unsupported(Func<ValueTask> operation)
                { try { await operation(); } catch (NotSupportedException) { return; } throw new InvalidOperationException("A windowed browser cursor override silently succeeded."); }
            }
            finally
            {
                try { await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.RestoreCursorInteractionState(original, owned); return true; }); }
                finally { try { await session.StopAsync(); } finally { Directory.Delete(nativeFiles, recursive: true); } }
            }
        }

        WebViewOptions Page(string name, bool composition = true) => new()
        {
            LocalPath = name + ".html", ExternalDrop = composition ? ExternalDropMode.NativeFiles : ExternalDropMode.Browser,
            ResourceHandler = (request, _) =>
            {
                if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
                var title = Path.GetFileNameWithoutExtension(request.Uri.AbsolutePath);
                string html = "<!doctype html><style>html,body{margin:0;width:100%;height:100%;cursor:crosshair;background:#eee}</style><title>Owned cursor interaction</title><script type=module>"
                    + "import{connectDesktopClient,defineEndpoint}from'/netwiv-desktop.js';window.cursorReport=async v=>{const c=await connectDesktopClient();try{return await c.invoke(defineEndpoint('cursor-report'),v);}finally{c.dispose();}};await cursorReport('ready:" + title + "');</script>";
                return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(html)));
            }
        };
    }

    private sealed record CursorShape(int Width, int Height, uint HotX, uint HotY, byte[] Mask, byte[] Color);
    private static bool SameCursorShape(CursorShape first, CursorShape second) => first.Width == second.Width && first.Height == second.Height && first.HotX == second.HotX && first.HotY == second.HotY && first.Mask.AsSpan().SequenceEqual(second.Mask) && first.Color.AsSpan().SequenceEqual(second.Color);

    private static unsafe CursorShape ReadCursorShape(nint cursor)
    {
        if (!GetCursorIconInfo(cursor, out CursorIconInfo info)) throw new InvalidOperationException("The visible native cursor has no bitmap.");
        nint dc = CreateCursorMemoryDc(0);
        try
        {
            if (dc == 0 || GetCursorBitmap(info.Mask, sizeof(CursorBitmap), out CursorBitmap mask) == 0) throw new InvalidOperationException("Native cursor shape readback failed.");
            return new(mask.Width, info.Color == 0 ? mask.Height / 2 : mask.Height, info.HotX, info.HotY, Read(info.Mask, 1), info.Color == 0 ? [] : Read(info.Color, 32));

            byte[] Read(nint bitmap, ushort depth)
            {
                if (GetCursorBitmap(bitmap, sizeof(CursorBitmap), out CursorBitmap value) == 0) throw new InvalidOperationException("Native cursor bitmap dimensions are unavailable.");
                int stride = (value.Width * depth + 31) / 32 * 4;
                var pixels = new byte[stride * value.Height];
                var header = new CursorBitmapInfo { Size = 40, Width = value.Width, Height = -value.Height, Planes = 1, Bits = depth, White = 0x00ffffff };
                fixed (byte* pointer = pixels)
                    if (GetCursorBitmapBits(dc, bitmap, 0, (uint)value.Height, pointer, ref header, 0) != value.Height) throw new InvalidOperationException("Native cursor bitmap readback is incomplete.");
                return pixels;
            }
        }
        finally { if (dc != 0) DeleteCursorMemoryDc(dc); if (info.Mask != 0) DeleteCursorBitmap(info.Mask); if (info.Color != 0) DeleteCursorBitmap(info.Color); }
    }
}

internal static partial class NativeDragFixture
{
    internal sealed record CursorInteractionState(Point Position, nint Foreground) { internal Point? LastInjected; }
    internal static CursorInteractionState CaptureCursorInteractionState()
    { Check(GetCursorPos(out Point position)); return new(position, NativeMethods.GetForegroundWindow()); }

    internal static unsafe void HoverCursorInteraction(nint root, nint view, CursorInteractionState state, bool windowed)
    {
        Point point = Center(view);
        CheckCursorTarget(root, view, point, windowed);
        Check(GetCursorPos(out Point current));
        int finalX = point.X + 3;
        if (current.X == finalX && current.Y == point.Y) finalX = point.X - 3;
        int left = GetCursorDesktopMetric(76), top = GetCursorDesktopMetric(77), width = GetCursorDesktopMetric(78), height = GetCursorDesktopMetric(79);
        if (width <= 1 || height <= 1) throw new InvalidOperationException("Owned pointer desktop coordinates are unavailable.");
        ClickInput* input = stackalloc ClickInput[2];
        for (int index = 0; index < 2; index++)
        {
            Point destination = new() { X = finalX - 1 + index, Y = point.Y };
            CheckCursorTarget(root, view, destination, windowed);
            input[index] = new() { X = (int)(((long)(destination.X - left) * 65535 + width / 2) / (width - 1)), Y = (int)(((long)(destination.Y - top) * 65535 + height / 2) / (height - 1)), Flags = 0xe001 };
        }
        if (SendInput(2, input, sizeof(ClickInput)) != 2) throw new InvalidOperationException("Windows did not admit the owned cursor movement.");
        state.LastInjected = new Point { X = finalX, Y = point.Y };
    }

    internal static nint CursorInteractionCurrent(nint root, nint view, bool windowed)
    {
        Check(GetCursorPos(out Point point)); CheckCursorTarget(root, view, point, windowed);
        var cursor = new InteractionCursorInfo { Size = (uint)Marshal.SizeOf<InteractionCursorInfo>() };
        if (!GetInteractionCursorInfo(ref cursor) || (cursor.Flags & 1) == 0 || cursor.Cursor == 0) throw new InvalidOperationException("The actual pointer cursor is not visible.");
        return cursor.Cursor;
    }

    internal static bool CursorInteractionVisible(nint root, nint view, bool windowed)
    {
        Check(GetCursorPos(out Point point)); CheckCursorTarget(root, view, point, windowed);
        var cursor = new InteractionCursorInfo { Size = (uint)Marshal.SizeOf<InteractionCursorInfo>() };
        if (!GetInteractionCursorInfo(ref cursor)) throw new InvalidOperationException("The actual pointer cursor visibility is unavailable.");
        return (cursor.Flags & 1) != 0;
    }

    private static void CheckCursorTarget(nint root, nint view, Point point, bool windowed)
    {
        nint hit = WindowFromPoint(point);
        bool foreground = NativeMethods.GetForegroundWindow() == root, ownedView = windowed ? hit != view && IsCursorChild(view, hit) : hit == view;
        bool ownedRoot = GetAncestor(hit, 2) == root;
        if (!foreground || !ownedView || !ownedRoot)
            throw new InvalidOperationException($"Owned WebView pointer prerequisite changed (foreground={foreground}, surface={ownedView}, root={ownedRoot}); no foreign input is authorized.");
    }

    internal static void RestoreCursorInteractionState(CursorInteractionState original, IReadOnlyCollection<nint> owned)
    {
        nint foreground = NativeMethods.GetForegroundWindow();
        if (owned.Contains(foreground))
        {
            if (IsWindow(original.Foreground) && !RestoreCursorForeground(original.Foreground)) throw new InvalidOperationException("The fixture could not restore its previous foreground window.");
        }
        if ((owned.Contains(foreground) || foreground == original.Foreground) && statePositionUnchanged()) MoveCursor(original.Position.X, original.Position.Y);
        bool statePositionUnchanged() => GetCursorPos(out Point current) &&
            (original.LastInjected is { } last ? current.X == last.X && current.Y == last.Y : current.X == original.Position.X && current.Y == original.Position.Y);
    }

    [StructLayout(LayoutKind.Sequential)] private struct InteractionCursorInfo { internal uint Size, Flags; internal nint Cursor; internal Point Position; }
    [LibraryImport("user32.dll", EntryPoint = "GetSystemMetrics")] private static partial int GetCursorDesktopMetric(int index);
    [LibraryImport("user32.dll", EntryPoint = "IsChild")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsCursorChild(nint parent, nint child);
    [LibraryImport("user32.dll", EntryPoint = "GetCursorInfo")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetInteractionCursorInfo(ref InteractionCursorInfo info);
    [LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool RestoreCursorForeground(nint window);
}
