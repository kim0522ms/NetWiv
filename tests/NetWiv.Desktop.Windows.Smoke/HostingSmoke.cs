using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;
using NetWiv.Desktop.Windows.Interop;

internal static partial class Program
{
    private static void RunHostingPolicyScenario()
    {
        try { _ = new WindowsDesktopBackend(new() { WebViewHosting = (WindowsWebViewHosting)99 }); throw new InvalidOperationException("Invalid hosting was accepted."); }
        catch (ArgumentOutOfRangeException) { }
        try { _ = new WindowsDesktopBackend(null!); throw new InvalidOperationException("Null hosting options were accepted."); }
        catch (ArgumentNullException) { }
        foreach (WindowsWebViewHosting hosting in Enum.GetValues<WindowsWebViewHosting>()) CheckHostingMatrix(hosting);
        RunCompositionBrowserScenario();
    }

    private static void CheckHostingMatrix(WindowsWebViewHosting hosting)
    {
        var options = new WindowsDesktopBackendOptions { WebViewHosting = hosting };
        var backend = new WindowsDesktopBackend(options);
        try { backend.ResolveCompositionHosting((ExternalDropMode)99); throw new InvalidOperationException("Invalid drop mode was accepted."); }
        catch (ArgumentOutOfRangeException) { }
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        using DesktopApplication app = builder.Build();
        Task startup = Task.CompletedTask;
        try { app.Run(session => new ValueTask(startup = Exercise(session))); }
        finally { startup.GetAwaiter().GetResult(); }

        async Task Exercise(DesktopSession session)
        {
            string profile = Path.Combine(Path.GetTempPath(), "netwiv-hosting-rejected-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (ExternalDropMode mode in Enum.GetValues<ExternalDropMode>())
                {
                    bool rejected = hosting == WindowsWebViewHosting.Windowed && mode == ExternalDropMode.NativeFiles;
                    bool composition = hosting == WindowsWebViewHosting.Composition || hosting == WindowsWebViewHosting.Automatic && mode == ExternalDropMode.NativeFiles;
                    var page = new WebViewOptions
                    {
                        ExternalDrop = mode, ProfileDirectory = rejected ? profile : null,
                        ResourceHandler = (_, _) => ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes("<!doctype html><title>Owned hosting matrix</title>")))
                    };
                    if (rejected)
                    {
                        try { await session.CreateWindowAsync(new() { Id = "hosting-rejected", Visible = false }, page); throw new InvalidOperationException("Windowed NativeFiles was created."); }
                        catch (NotSupportedException) { }
                        if (Directory.Exists(profile) || await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0)
                            throw new InvalidOperationException("Rejected hosting allocated a profile or native window owner.");
                        continue;
                    }
                    if (backend.ResolveCompositionHosting(mode) != composition) throw new InvalidOperationException("Hosting options were not snapshotted.");
                    DesktopWindow window = await session.CreateWindowAsync(new() { Id = "hosting-matrix", Visible = false }, page);
                    bool cursor = (await window.GetInteractionCapabilitiesAsync()).HasFlag(WindowInteractionCapabilities.CursorIcon);
                    bool nativeFiles = (await window.WebView.GetInputCapabilitiesAsync()).HasFlag(WebViewInputCapabilities.NativeFileDrop);
                    if (cursor != composition || nativeFiles != composition) throw new InvalidOperationException("Native hosting capabilities disagree with the selected controller.");
                    DesktopWebView child = await window.CreateWebViewAsync("hosting-matrix-child", page, new(5, 5, 100, 80));
                    if ((await child.GetInputCapabilitiesAsync()).HasFlag(WebViewInputCapabilities.NativeFileDrop) != composition)
                        throw new InvalidOperationException("Child creation ignored the backend hosting policy.");
                    if (hosting == WindowsWebViewHosting.Windowed)
                    {
                        try { await window.CreateWebViewAsync("hosting-rejected-child", page with { ExternalDrop = ExternalDropMode.NativeFiles, ProfileDirectory = profile }, new(5, 5, 100, 80)); throw new InvalidOperationException("Windowed NativeFiles child was created."); }
                        catch (NotSupportedException) { }
                        if (Directory.Exists(profile)) throw new InvalidOperationException("Rejected child hosting allocated a profile.");
                    }
                    await window.CloseAsync();
                    if (!child.IsClosed || await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0)
                        throw new InvalidOperationException("Hosting matrix retained native owners.");
                }
                Console.WriteLine("PASS: hosting matrix " + hosting);
            }
            finally { await session.StopAsync(); if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true); }
        }
    }

    private static void RunCompositionBrowserScenario()
    {
        var reports = Channel.CreateUnbounded<string>();
        var nativeDrops = Channel.CreateUnbounded<FileDragEvent>();
        var textDown = Signal();
        Func<ValueTask>? revoke = null;
        string? revocationView = null;
        TaskCompletionSource? revoked = null;
        var backend = new WindowsDesktopBackend(new() { WebViewHosting = WindowsWebViewHosting.Composition });
        var builder = DesktopApplication.CreateBuilder(backend);
        builder.ExitOnLastWindowClose = false;
        builder.Endpoints.Add("hosting-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        {
            if (value == "text-down") textDown.TrySetResult();
            else reports.Writer.TryWrite(value);
            return ValueTask.FromResult(value);
        });
        builder.Endpoints.Add("hosting-revoke", SmokeJson.Default.String, SmokeJson.Default.String, async (value, context, _) =>
        {
            if (context.WebViewId != revocationView || revoke is not { } mutation) throw new InvalidOperationException("Unexpected hosting revocation caller.");
            try { await mutation(); revoked!.TrySetResult(); }
            catch (Exception error) { revoked!.TrySetException(error); throw; }
            return value;
        });
        builder.Permissions.AllowLocal("hosting-report"); builder.Permissions.AllowLocal("hosting-revoke");
        using DesktopApplication app = builder.Build();
        Task startup = Task.CompletedTask;
        try { app.Run(session => new ValueTask(startup = Exercise(session))); }
        finally { startup.GetAwaiter().GetResult(); }

        async Task Exercise(DesktopSession session)
        {
            var original = await session.Dispatcher.InvokeAsync(NativeDragFixture.CaptureCursorInteractionState);
            List<nint> owned = [];
            string directory = Path.Combine(Path.GetTempPath(), "netwiv-browser-drop-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string[] paths = [Path.Combine(directory, "one.txt"), Path.Combine(directory, "two.txt")];
            File.WriteAllText(paths[0], "first synthetic payload"); File.WriteAllText(paths[1], "second synthetic payload");
            try
            {
                DesktopWindow main = await session.CreateWindowAsync(new() { Id = "hosting-browser", Width = 700, Height = 500 }, Page("hosting-main"));
                nint mainHandle = ((INativeWindowHandle)main.Host).Handle; owned.Add(mainHandle);
                main.WebView.FileDrag += value => nativeDrops.Writer.TryWrite(value);
                await ReadInputReport(reports.Reader, "ready:hosting-main");
                await Activate(main);
                await FileDrop(main.WebView);
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.DragHostingText(mainHandle, mainHandle, original, textDown.Task, (WindowsWindow)main.Host));
                await ReadInputReport(reports.Reader, "text-drop:owned-text:true");
                Console.WriteLine("PASS: initial Browser file payload and internal text drag");
                await Arm(main.WebView, "click", "document.querySelector('#click').addEventListener('click',e=>void report('click:'+e.isTrusted),{once:true});");
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.ClickHosting(mainHandle, mainHandle, 60, 90, original));
                await ReadInputReport(reports.Reader, "click:true");
                await Arm(main.WebView, "edit", "document.querySelector('#first').addEventListener('focus',e=>void report('edit-focus:'+e.isTrusted),{once:true});document.querySelector('#first').addEventListener('input',e=>void report('edit:'+e.target.value+':'+e.isTrusted),{once:true});");
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.ClickHosting(mainHandle, mainHandle, 60, 30, original));
                await ReadInputReport(reports.Reader, "edit-focus:true");
                await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.TypeOwnedKey(mainHandle, NativeMethods.GetFocus(), 'K'); return true; });
                await ReadInputReport(reports.Reader, "edit:K:true");
                await Arm(main.WebView, "tab", "document.querySelector('#last').addEventListener('focus',e=>void report('tab:'+document.activeElement.id+':'+e.isTrusted),{once:true});");
                await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.TabHosting(mainHandle, NativeMethods.GetFocus()); return true; });
                await ReadInputReport(reports.Reader, "tab:last:true");
                await Arm(main.WebView, "wheel", "document.addEventListener('pointermove',e=>void report('wheel-target:'+e.isTrusted),{once:true});window.checkWheel=true;");
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.MoveToWheelTarget(mainHandle, original));
                await ReadInputReport(reports.Reader, "wheel-target:true");
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.WheelHosting(mainHandle, mainHandle));
                await ReadInputReport(reports.Reader, "wheel:true");
                nint keyboardFocus = await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus);
                DesktopWindow policy = await session.CreateWindowAsync(new() { Id = "hosting-nonfocusable", Focusable = false, Width = 350, Height = 260 }, Page("hosting-policy"));
                nint policyHandle = ((INativeWindowHandle)policy.Host).Handle; owned.Add(policyHandle);
                await ReadInputReport(reports.Reader, "ready:hosting-policy");
                await CheckForeground(session, mainHandle, "nonfocusable Browser composition creation");
                await Arm(policy.WebView, "policy-pointer", "document.addEventListener('pointerdown',e=>void report('policy-pointer:'+e.isTrusted),{once:true});");
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.ClickHostingPolicy(mainHandle, policyHandle, original));
                await ReadInputReport(reports.Reader, "policy-pointer:true");
                await CheckForeground(session, mainHandle, "nonfocusable Browser composition pointer");
                if (await session.Dispatcher.InvokeAsync(NativeMethods.GetFocus) != keyboardFocus) throw new InvalidOperationException("Nonfocusable composition pointer input moved keyboard focus.");
                await policy.CloseAsync();
                Console.WriteLine("PASS: trusted click, text, Tab, wheel and nonfocusable Browser input");
                await Cursor(main, main.WebView, CursorIcon.Grab, "browser-grab");

                await main.WebView.SetExternalDropModeAsync(ExternalDropMode.Disabled);
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(mainHandle, paths, expectedEffect: 0));
                await DomCount(main.WebView, 2);
                await main.WebView.SetExternalDropModeAsync(ExternalDropMode.NativeFiles);
                await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(mainHandle, paths));
                await AssertNativeDrop(nativeDrops.Reader, paths, FileDragKind.Dropped);
                await DomCount(main.WebView, 2);
                await main.WebView.SetExternalDropModeAsync(ExternalDropMode.Browser);
                await FileDrop(main.WebView);
                await BrowserRevocation(main.WebView, () => main.WebView.SetExternalDropModeAsync(ExternalDropMode.Disabled), "mode");
                await DomCount(main.WebView, 3);
                await main.WebView.SetExternalDropModeAsync(ExternalDropMode.Browser);
                await BrowserRevocation(main.WebView, () => main.WebView.NavigateAsync(new Uri(session.LocalAssetBase, "hosting-navigated.html")), "navigation");
                await ReadInputReport(reports.Reader, "ready:hosting-navigated");
                await FileDrop(main.WebView);
                await Cursor(main, main.WebView, CursorIcon.Grab, "browser-navigation");

                DesktopWebView child = await main.CreateWebViewAsync("hosting-child", Page("hosting-child"), new(20, 20, 300, 230));
                child.FileDrag += value => nativeDrops.Writer.TryWrite(value);
                await ReadInputReport(reports.Reader, "ready:hosting-child");
                await FileDrop(child);
                DesktopWindow destination = await session.CreateWindowAsync(new() { Id = "hosting-destination", InitiallyFocused = false, Width = 650, Height = 470 }, Page("hosting-destination"));
                nint destinationHandle = ((INativeWindowHandle)destination.Host).Handle; owned.Add(destinationHandle);
                await ReadInputReport(reports.Reader, "ready:hosting-destination");
                await destination.SetCursorAsync(CursorIcon.Grabbing);
                nint childHandle = ((INativeWindowHandle)child.Host).Handle;
                await child.ReparentAsync(destination, new(20, 20, 300, 230));
                await Activate(destination);
                if (((INativeWindowHandle)child.Host).Handle != childHandle) throw new InvalidOperationException("Hosting policy replaced a reparented controller.");
                await FileDrop(child);
                await Cursor(destination, child, CursorIcon.Grabbing, "browser-reparent");
                await main.CloseAsync();
                await child.NavigateAsync(new Uri(session.LocalAssetBase, "hosting-child-next.html"));
                await ReadInputReport(reports.Reader, "ready:hosting-child-next");
                await FileDrop(child);
                await Cursor(destination, child, CursorIcon.Grabbing, "browser-child-navigation");
                await child.CloseAsync();
                await Cursor(destination, destination.WebView, CursorIcon.Default, "browser-reset");
                await destination.CloseAsync();
                if (nativeDrops.Reader.TryRead(out _) || await session.Dispatcher.InvokeAsync(() => backend.OwnedWindowCount) != 0)
                    throw new InvalidOperationException("Browser hosting leaked native paths or retained native owners.");
                Console.WriteLine("PASS: initial Browser composition, DOM drops, internal drag, trusted input, cursor and lifecycle");

                async Task Activate(DesktopWindow window)
                {
                    nint root = ((INativeWindowHandle)window.Host).Handle;
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.ActivateOwnedWindow(root));
                    await window.FocusAsync(); await CheckForeground(session, root, "composition hosting activation");
                }
                async Task Arm(DesktopWebView view, string stage, string script)
                { await view.EvaluateAsync(script + "void report('armed:" + stage + "');"); await ReadInputReport(reports.Reader, "armed:" + stage); }
                async Task FileDrop(DesktopWebView view)
                {
                    nint target = ((INativeWindowHandle)view.Host).Handle;
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(target, paths));
                    await ReadInputReport(reports.Reader, "files:one.txt:first synthetic payload|two.txt:second synthetic payload:true");
                    if (nativeDrops.Reader.TryRead(out _)) throw new InvalidOperationException("Browser drop exposed host path callbacks.");
                }
                async Task DomCount(DesktopWebView view, int expected)
                { await view.EvaluateAsync("void report('dom:'+window.dropCount);"); await ReadInputReport(reports.Reader, "dom:" + expected); }
                async Task BrowserRevocation(DesktopWebView view, Func<ValueTask> mutation, string stage)
                {
                    revoke = mutation; revocationView = view.Id; revoked = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    await Arm(view, stage, "document.addEventListener('dragenter',()=>void call('hosting-revoke','revoke').catch(()=>{}),{once:true});");
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(((INativeWindowHandle)view.Host).Handle, paths, expectedEffect: 0, beforeDrop: revoked!.Task));
                    await revoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    revoke = null; revocationView = null;
                }
                async Task Cursor(DesktopWindow window, DesktopWebView view, CursorIcon icon, string stage)
                {
                    await window.SetCursorAsync(icon);
                    nint root = ((INativeWindowHandle)window.Host).Handle, target = ((INativeWindowHandle)view.Host).Handle;
                    CursorShape expected = await session.Dispatcher.InvokeAsync(() =>
                    {
                        if (icon == CursorIcon.Default) return ReadCursorShape(NativeMethods.LoadCursor(0, 32512));
                        using var cursor = WindowsCursor.Create(icon, NativeMethods.GetDpiForWindow(root)); return ReadCursorShape(cursor.Value);
                    });
                    // Require the correct native state on two independently acknowledged
                    // pointer moves. Repeated samples of one move cannot prove persistence.
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    foreach (string probe in new[] { stage, stage + "-again" })
                    {
                        await Arm(view, probe, "document.addEventListener('pointermove',e=>void report('hover:" + probe + ":'+e.isTrusted),{once:true});");
                        await NativeDragFixture.OnSourceThread(() => NativeDragFixture.HoverCursorInteraction(root, target, original, false));
                        await ReadInputReport(reports.Reader, "hover:" + probe + ":true");
                        while (true)
                        {
                            bool matches = await session.Dispatcher.InvokeAsync(() => SameCursorShape(expected, ReadCursorShape(NativeDragFixture.CursorInteractionCurrent(root, target, false))));
                            if (matches) break;
                            await Task.Delay(25, deadline.Token);
                        }
                    }
                }
            }
            finally
            {
                try { await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.RestoreCursorInteractionState(original, owned); return true; }); }
                finally { try { await session.StopAsync(); } finally { Directory.Delete(directory, recursive: true); } }
            }
        }

        WebViewOptions Page(string name) => new()
        {
            LocalPath = name + ".html", ExternalDrop = ExternalDropMode.Browser,
            ResourceHandler = (request, _) =>
            {
                if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module)) return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
                string title = Path.GetFileNameWithoutExtension(request.Uri.AbsolutePath);
                string html = """
                    <!doctype html><title>Owned composition Browser fixture</title>
                    <style>html,body{margin:0;min-height:2000px}#first{position:absolute;left:20px;top:20px;width:180px}#last{position:absolute;left:230px;top:20px;width:180px}#click{position:absolute;left:20px;top:70px;width:120px;height:40px}#source{position:absolute;left:20px;top:125px;width:100px;height:30px;user-select:none}</style>
                    <input id=first><input id=last><button id=click>Owned click</button><div id=source draggable=true>Owned text</div>
                    <script type=module>
                    import{connectDesktopClient,defineEndpoint}from'/netwiv-desktop.js';
                    window.call=async(id,value)=>{const c=await connectDesktopClient();try{return await c.invoke(defineEndpoint(id),value);}finally{c.dispose();}};
                    window.report=v=>call('hosting-report',v);window.dropCount=0;
                    document.addEventListener('wheel',e=>{
                      if(!window.checkWheel)return;
                      window.checkWheel=false;e.preventDefault();void report('wheel:'+e.isTrusted);
                    },{passive:false});
                    document.querySelector('#source').addEventListener('pointerdown',()=>void report('text-down'));
                    document.querySelector('#source').addEventListener('dragstart',e=>{e.dataTransfer.setData('text/plain','owned-text');e.dataTransfer.effectAllowed='copy';});
                    document.addEventListener('dragover',e=>e.preventDefault());
                    document.addEventListener('drop',async e=>{e.preventDefault();window.dropCount++;const files=[...e.dataTransfer.files],text=e.dataTransfer.getData('text/plain'),trusted=e.isTrusted;
                      if(files.length)await report('files:'+(await Promise.all(files.map(async f=>f.name+':'+await f.text()))).join('|')+':'+trusted);
                      else await report('text-drop:'+text+':'+trusted);});
                    """ + "await report('ready:" + title + "');</script>";
                return ValueTask.FromResult(new ResourceResponse(200, "text/html", Encoding.UTF8.GetBytes(html)));
            }
        };
    }
}

internal static partial class NativeDragFixture
{
    internal static unsafe void ClickHosting(nint root, nint view, int x, int y, CursorInteractionState state)
    {
        Point point = HostingPoint(view, x, y); MoveHosting(root, view, point, state);
        HostingButton(root, view, true);
        HostingButton(root, view, false);
    }

    internal static unsafe void DragHostingText(nint root, nint view, CursorInteractionState state, Task textDown, WindowsWindow host)
    {
        Point start = HostingPoint(view, 50, 140), end = Center(view);
        MoveHosting(root, view, start, state); HostingButton(root, view, true);
        try
        {
            textDown.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
            // OLE may start its nested drag loop after the first move. Keep sending
            // owned motion until the renderer accepts the drag, then release.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            for (int step = 1; !host.BrowserDragAccepted; step++)
            {
                var point = step < 12
                    ? new Point { X = start.X + (end.X - start.X) * step / 12, Y = start.Y + (end.Y - start.Y) * step / 12 }
                    : new Point { X = end.X + (step & 1), Y = end.Y };
                MoveHosting(root, view, point, state);
                if (deadline.Token.WaitHandle.WaitOne(25)) throw new TimeoutException("OLE did not accept the internal drag.");
            }
        }
        finally { HostingButton(root, view, false); }
    }

    internal static void MoveToWheelTarget(nint root, CursorInteractionState state) => MoveHosting(root, root, Center(root), state);

    internal static unsafe void WheelHosting(nint root, nint view)
    {
        CheckCursorTarget(root, view, Center(view), false);
        ClickInput input = new() { Data = unchecked((uint)-120), Flags = 0x800 };
        if (SendInput(1, &input, sizeof(ClickInput)) != 1) throw new InvalidOperationException("Owned wheel input was not admitted.");
    }

    internal static unsafe void TabHosting(nint root, nint expectedFocus)
    {
        if (NativeMethods.GetForegroundWindow() != root || GetFocus() != expectedFocus || GetAncestor(expectedFocus, 2) != root)
            throw new InvalidOperationException("Owned Tab prerequisite changed; no key was injected.");
        KeyInput* input = stackalloc KeyInput[2];
        input[0] = new() { Type = 1, VirtualKey = 9 }; input[1] = new() { Type = 1, VirtualKey = 9, Flags = 2 };
        uint accepted = SendInput(2, input, sizeof(KeyInput));
        if (accepted == 1 && SendInput(1, input + 1, sizeof(KeyInput)) != 1) throw new InvalidOperationException("Owned Tab key could not be released.");
        if (accepted != 2) throw new InvalidOperationException("Owned Tab input was not admitted.");
    }

    internal static void ClickHostingPolicy(nint sentinel, nint policy, CursorInteractionState state)
    {
        bool topmost = (unchecked((uint)NativeMethods.GetWindowLongPtr(policy, -20)) & 8) != 0;
        try
        {
            Check(SetWindowPos(policy, -1, 0, 0, 0, 0, 0x13));
            MoveHosting(policy, policy, HostingPoint(policy, 60, 90), state, sentinel);
            HostingButton(policy, policy, true, sentinel);
            HostingButton(policy, policy, false, sentinel);
        }
        finally { if (IsWindow(policy)) Check(SetWindowPos(policy, topmost ? -1 : -2, 0, 0, 0, 0, 0x13)); }
    }

    private static Point HostingPoint(nint view, int x, int y)
    {
        double scale = NativeMethods.GetDpiForWindow(view) / 96d;
        Point point = new() { X = (int)Math.Round(x * scale), Y = (int)Math.Round(y * scale) };
        Check(ClientToScreen(view, ref point)); return point;
    }

    private static unsafe void MoveHosting(nint root, nint view, Point point, CursorInteractionState state, nint foreground = 0)
    {
        CheckHostingTarget(foreground == 0 ? root : foreground, root, view, point);
        int left = GetCursorDesktopMetric(76), top = GetCursorDesktopMetric(77), width = GetCursorDesktopMetric(78), height = GetCursorDesktopMetric(79);
        if (width <= 1 || height <= 1) throw new InvalidOperationException("Owned pointer coordinates are unavailable.");
        ClickInput input = new() { X = (int)(((long)(point.X - left) * 65535 + width / 2) / (width - 1)), Y = (int)(((long)(point.Y - top) * 65535 + height / 2) / (height - 1)), Flags = 0xe001 };
        if (SendInput(1, &input, sizeof(ClickInput)) != 1) throw new InvalidOperationException("Owned composition pointer movement was not admitted.");
        state.LastInjected = point;
    }

    private static unsafe void HostingButton(nint root, nint view, bool down, nint foreground = 0)
    {
        if (down) { Check(GetCursorPos(out Point point)); CheckHostingTarget(foreground == 0 ? root : foreground, root, view, point); }
        ClickInput input = new() { Flags = down ? 2u : 4u };
        if (SendInput(1, &input, sizeof(ClickInput)) != 1) throw new InvalidOperationException("Owned pointer button was not admitted.");
    }

    private static void CheckHostingTarget(nint foreground, nint root, nint view, Point point)
    {
        nint hit = WindowFromPoint(point);
        if (NativeMethods.GetForegroundWindow() != foreground || hit != view || GetAncestor(hit, 2) != root)
            throw new InvalidOperationException("Owned hosting pointer prerequisite changed; no foreign input is authorized.");
    }
}
