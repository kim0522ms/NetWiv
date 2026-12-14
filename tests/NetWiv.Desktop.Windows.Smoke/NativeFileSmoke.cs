using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;
using NetWiv.Desktop.Windows;

internal static partial class Program
{
    private static void RunNativeFileScenario(bool osPointers = false)
    {
        string directory = Path.Combine(Path.GetTempPath(), "netwiv-drag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string[] paths = [Path.Combine(directory, "한글-첫째.txt"), Path.Combine(directory, "second-λ.txt")];
        foreach (string path in paths) File.WriteAllText(path, "owned synthetic drag fixture");
        var reports = Channel.CreateUnbounded<string>();
        var events = Channel.CreateUnbounded<FileDragEvent>();
        var builder = DesktopApplication.CreateBuilder(new WindowsDesktopBackend());
        builder.Endpoints.Add("native-drop-report", SmokeJson.Default.String, SmokeJson.Default.String, (value, _, _) =>
        { reports.Writer.TryWrite(value); return ValueTask.FromResult(value); });
        builder.Permissions.AllowLocal("native-drop-report");
        using DesktopApplication app = builder.Build();
        try
        {
            app.Run(async session =>
            {
                WebViewOptions NativeFileOptions(string page) => DragPage(new Uri(session.LocalAssetBase, page));

                try
                {
                    Console.WriteLine("Native file drag: creating composition view");
                    DesktopWindow window = await session.CreateWindowAsync(new WindowOptions
                    { Id = "native-files", Width = 650, Height = 420, Position = new PhysicalPoint(120, 120) }, NativeFileOptions("main.html"));
                    await ReadInputReport(reports.Reader, "ready:/main.html");
                    Console.WriteLine("Native file drag: composition document ready");
                    window.WebView.FileDrag += change => events.Writer.TryWrite(change);
                    if (!(await window.WebView.GetInputCapabilitiesAsync()).HasFlag(WebViewInputCapabilities.NativeFileDrop))
                        throw new InvalidOperationException("Composition file-drop capability was absent.");
                    nint handle = ((INativeWindowHandle)window.Host).Handle;
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.CheckControl(handle, paths));
                    await session.Dispatcher.InvokeAsync(() => true);
                    while (events.Reader.TryRead(out _)) { }
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(handle, paths));
                    Console.WriteLine("Native file drag: control and viewport completed");
                    await AssertNativeDrop(events.Reader, paths, FileDragKind.Dropped);
                    await window.WebView.EvaluateAsync("report('dom:'+document.querySelector('input[type=file]').files.length+':'+window.domDrops);");
                    await ReadInputReport(reports.Reader, "dom:0:0");
                    await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.Click(handle, 50, 90); return true; });
                    await ReadInputReport(reports.Reader, "click");
                    await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.Click(handle, 60, 30); NativeDragFixture.TypeCharacter(handle, 'Z'); return true; });
                    await window.WebView.EvaluateAsync("report('edit:'+document.querySelector('#edit').value+':'+document.hasFocus());");
                    await ReadInputReport(reports.Reader, "edit:Z:true");
                    if (!osPointers)
                    {
                        // The edit above already proved browser focus. Forward packets before
                        // automation or another window can change activation. OS ingress has its own gate.
                        await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.ForwardOwnedPointer((WindowsWindow)window.Host, false); return true; });
                        await ReadInputReport(reports.Reader, "pointer:touch");
                        await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.ForwardOwnedPointer((WindowsWindow)window.Host, true); return true; });
                        await ReadInputReport(reports.Reader, "pointer:pen");
                    }
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.CheckAutomation(handle));

                    // A native leave/cancel delivers no Drop and retains path order.
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(handle, paths, leave: true));
                    await AssertNativeDrop(events.Reader, paths, FileDragKind.Left);
                    await window.WebView.SetExternalDropModeAsync(ExternalDropMode.Disabled);
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(handle, paths, expectedEffect: 0));
                    if (events.Reader.TryRead(out _)) throw new InvalidOperationException("Disabled drop emitted native paths.");
                    await window.WebView.SetExternalDropModeAsync(ExternalDropMode.NativeFiles);

                    // Mutation is performed by an ordinary deferred app callback, inside the
                    // drag's nested native pump; its old gesture must remain revoked.
                    var revoked = Signal();
                    async void RevokeMode(FileDragEvent change)
                    {
                        if (change.Kind != FileDragKind.Entered) return;
                        try { await window.WebView.SetExternalDropModeAsync(ExternalDropMode.Browser); revoked.TrySetResult(); }
                        catch (Exception error) { revoked.TrySetException(error); }
                    }
                    window.WebView.FileDrag += RevokeMode;
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(handle, paths, expectedEffect: 0, beforeDrop: revoked.Task));
                    await revoked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    window.WebView.FileDrag -= RevokeMode;
                    while (events.Reader.TryRead(out FileDragEvent? change))
                        if (change.Kind == FileDragKind.Dropped) throw new InvalidOperationException("Revoked native drag reached the replacement mode.");
                    await window.WebView.EvaluateAsync("report('dom:'+document.querySelector('input[type=file]').files.length+':'+window.domDrops);");
                    await ReadInputReport(reports.Reader, "dom:0:0");
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(handle, paths));
                    await ReadInputReport(reports.Reader, "browser:2");
                    await window.WebView.SetExternalDropModeAsync(ExternalDropMode.NativeFiles);
                    var navigated = Signal();
                    async void RevokeNavigation(FileDragEvent change)
                    {
                        if (change.Kind != FileDragKind.Entered) return;
                        try { await window.WebView.NavigateAsync(new Uri(session.LocalAssetBase, "next.html")); navigated.TrySetResult(); }
                        catch (Exception error) { navigated.TrySetException(error); }
                    }
                    window.WebView.FileDrag += RevokeNavigation;
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(handle, paths, expectedEffect: 0, beforeDrop: navigated.Task));
                    await navigated.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    window.WebView.FileDrag -= RevokeNavigation;
                    await ReadInputReport(reports.Reader, "ready:/next.html");
                    while (events.Reader.TryRead(out FileDragEvent? change))
                        if (change.Kind == FileDragKind.Dropped) throw new InvalidOperationException("Navigation admitted an old native drag.");

                    DesktopWebView child = await window.CreateWebViewAsync("drop-child", NativeFileOptions("child.html"), new LogicalRect(200, 20, 300, 300));
                    await ReadInputReport(reports.Reader, "ready:/child.html");
                    var childEvents = Channel.CreateUnbounded<FileDragEvent>();
                    var parentDrops = 0;
                    void Observe(DesktopWebView view, FileDragEvent change)
                    {
                        if (change.Kind != FileDragKind.Dropped || view != child) return;
                        if (Math.Abs(change.WindowPosition.X - change.Position.X - 200) > 1 ||
                            Math.Abs(change.WindowPosition.Y - change.Position.Y - 20) > 1)
                            throw new InvalidOperationException("Child and parent drag coordinates diverged.");
                        Interlocked.Increment(ref parentDrops);
                    }
                    window.FileDrag += Observe;
                    child.FileDrag += change => childEvents.Writer.TryWrite(change);
                    nint childHandle = ((INativeWindowHandle)child.Host).Handle;
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(childHandle, paths));
                    await AssertNativeDrop(childEvents.Reader, paths, FileDragKind.Dropped);
                    DesktopWindow destination = await session.CreateWindowAsync(new WindowOptions
                    { Id = "drop-destination", Width = 650, Height = 420, Position = new PhysicalPoint(160, 160) },
                        NativeFileOptions("destination.html") with { ExternalDrop = ExternalDropMode.Disabled });
                    await ReadInputReport(reports.Reader, "ready:/destination.html");
                    await child.ReparentAsync(destination, new LogicalRect(200, 20, 300, 300));
                    if (parentDrops != 1) throw new InvalidOperationException("Initial parent missed or duplicated a drop.");
                    window.FileDrag += (view, _) => { if (view == child) throw new InvalidOperationException("Stale parent received drag."); };
                    destination.FileDrag += Observe;
                    nint destinationHandle = ((INativeWindowHandle)destination.Host).Handle;
                    if (((INativeWindowHandle)child.Host).Handle != childHandle || NativeDragFixture.ParentOf(childHandle) != destinationHandle)
                        throw new InvalidOperationException("Composition reparent replaced its native container.");
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.Drag(childHandle, paths));
                    await AssertNativeDrop(childEvents.Reader, paths, FileDragKind.Dropped);
                    await NativeDragFixture.OnSourceThread(() => NativeDragFixture.CheckAutomation(childHandle));
                    if (parentDrops != 2) throw new InvalidOperationException("New parent missed or duplicated a drop.");
                    Console.WriteLine("Native file drag: navigation and child reparent checked");
                    if (osPointers)
                    {
                        nint pointerControl = await session.Dispatcher.InvokeAsync(() => NativeDragFixture.CreatePointerControl(destinationHandle));
                        try
                        {
                            var down = NativeDragFixture.WaitForPointerControl(pointerControl);
                            await NativeDragFixture.OnSourceThread(() => NativeDragFixture.InjectOwnedPointer(pointerControl, false, down));
                        }
                        finally { await session.Dispatcher.InvokeAsync(() => { NativeDragFixture.DestroyPointerControl(pointerControl); return true; }); }
                        await child.EvaluateAsync("document.addEventListener('pointerup',e=>{if(e.pointerType!=='mouse')void report('released:'+e.pointerType);});void report('ready:reparented');");
                        await ReadInputReport(reports.Reader, "ready:reparented");
                        await NativeDragFixture.OnSourceThread(() => NativeDragFixture.ActivateOwnedWindow(destinationHandle));
                        await destination.FocusAsync();
                        await child.FocusAsync();
                        await CheckForeground(session, destinationHandle, "composition pointer activation");
                        foreach (var pen in new[] { false, true })
                        {
                            var kind = pen ? "pen" : "touch";
                            var down = ReadInputReport(reports.Reader, "pointer:" + kind);
                            await NativeDragFixture.OnSourceThread(() => NativeDragFixture.InjectOwnedPointer(childHandle, pen, down,
                                () => ReadInputReport(reports.Reader, "released:" + kind)));
                        }
                    }

                    // Exercise the same native operation scope used by IDropTarget with
                    // synchronous child completion during a reentrant close request.
                    Task closed = await session.Dispatcher.InvokeAsync(() =>
                    {
                        var native = (WindowsWindow)destination.Host;
                        int result = native.InputCallback(() =>
                        {
                            native.Destroy();
                            if (!child.IsClosed) throw new InvalidOperationException("The callback regression did not complete its native child.");
                            if (!NativeDragFixture.WindowExists(destinationHandle) || native.NativeClosed.IsCompleted)
                                throw new InvalidOperationException("Native owners were destroyed inside an input callback.");
                        });
                        if (result != 0) throw new InvalidOperationException("Native callback teardown guard failed.");
                        return native.NativeClosed;
                    });
                    await closed.WaitAsync(TimeSpan.FromSeconds(5));
                    if (!child.IsClosed) throw new InvalidOperationException("Composition child outlived its parent.");
                    await window.CloseAsync();
                }
                finally { await session.StopAsync(); }
            });
        }
        finally { Directory.Delete(directory, true); }
    }

    private static WebViewOptions DragPage(Uri source) => new()
    {
        Source = source,
        ExternalDrop = ExternalDropMode.NativeFiles,
        ResourceHandler = (request, _) =>
        {
            if (FrontendAssets.TryGetValue(request.Uri.AbsolutePath, out byte[]? module))
                return ValueTask.FromResult(new ResourceResponse(200, "text/javascript", module));
            return ValueTask.FromResult(new ResourceResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes("""
                <!doctype html><title>Owned native file drop</title>
                <style>#edit{position:absolute;left:20px;top:20px}#click{position:absolute;left:20px;top:70px;width:120px;height:45px;cursor:pointer}input[type=file]{position:absolute;top:140px}</style>
                <input type=file multiple><input id=edit><button id=click>Click</button>
                <script type=module>import {connectDesktopClient,defineEndpoint} from '/netwiv-desktop.js';
                // Reparenting replaces the document grant. Obtain the current client for each report.
                window.report=async value=>{const client=await connectDesktopClient();try{return await client.invoke(defineEndpoint('native-drop-report'),value);}finally{client.dispose();}};
                window.domDrops=0;document.addEventListener('dragover',event=>event.preventDefault());
                document.addEventListener('drop',event=>{event.preventDefault();window.domDrops++;report('browser:'+event.dataTransfer.files.length);});
                document.addEventListener('pointerdown',event=>{if(event.pointerType!=='mouse')report('pointer:'+event.pointerType);});
                document.querySelector('#click').onclick=()=>report('click');
                if(document.readyState!=='complete')await new Promise(resolve=>window.addEventListener('load',resolve,{once:true}));
                await report('ready:'+location.pathname);</script>
                """)));
        }
    };

    private static async Task AssertNativeDrop(ChannelReader<FileDragEvent> events, string[] paths, FileDragKind terminal)
    {
        bool entered = false, over = false;
        while (true)
        {
            FileDragEvent change = await events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (!change.Paths.SequenceEqual(paths)) throw new InvalidOperationException("Native Unicode paths lost order.");
            if (change.Kind == FileDragKind.Entered) { if (entered) throw new InvalidOperationException("Duplicate native Enter."); entered = true; }
            if (change.Kind == FileDragKind.Over) { if (!entered) throw new InvalidOperationException("Native Over preceded Enter."); over = true; }
            if (change.Kind == terminal)
            { if (!entered || !over) throw new InvalidOperationException("Native drag lifecycle was incomplete."); return; }
            if (change.Kind is FileDragKind.Dropped or FileDragKind.Left) throw new InvalidOperationException("Unexpected native drag termination.");
        }
    }
}

internal static partial class NativeDragFixture
{
    private static readonly Guid DataObjectId = new("0000010e-0000-0000-C000-000000000046");
    private const int DropResult = 0x40100, CancelResult = 0x40101;

    internal static Task OnSourceThread(Action action)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            nint previousDpi = SetThreadDpiAwarenessContext(-4);
            int initialized = OleInitialize(0);
            try { Check(initialized); action(); completion.TrySetResult(); }
            catch (Exception error) { completion.TrySetException(error); }
            finally { if (initialized >= 0) OleUninitialize(); if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return completion.Task;
    }

    internal static unsafe void CheckControl(nint window, string[] paths)
    {
        Point target = Center(window);
        nint control = CreateWindow(8, "BUTTON", "Owned drag control", 0x90000000, target.X + 180, target.Y, 100, 70, window, 0, 0, 0);
        if (control == 0) throw new InvalidOperationException("Could not create owned drag control.");
        var sink = new ControlTarget();
        void* targetPointer = ComInterfaceMarshaller<ISmokeDropTarget>.ConvertToUnmanaged(sink);
        try
        {
            Check(RegisterDragDrop(control, (nint)targetPointer));
            Run(window, control, paths, false, 1);
            if (sink.Entered == 0 || sink.Dropped != 1) throw new InvalidOperationException($"Native control drag did not reach OLE target ({sink.Entered}/{sink.Dropped}).");
        }
        finally { Check(RevokeDragDrop(control)); ComInterfaceMarshaller<ISmokeDropTarget>.Free(targetPointer); DestroyWindow(control); }
    }

    internal static void Drag(nint window, string[] paths, bool leave = false, uint expectedEffect = 1, Task? beforeDrop = null) => Run(window, window, paths, leave, expectedEffect, beforeDrop);

    internal static void Click(nint window, int x, int y)
    {
        double scale = GetDpiForWindow(window) / 96d;
        x = checked((int)Math.Round(x * scale, MidpointRounding.AwayFromZero));
        y = checked((int)Math.Round(y * scale, MidpointRounding.AwayFromZero));
        nint point = (nint)((y << 16) | (x & 0xffff));
        SendMessage(window, 0x0200, 0, point);
        SendMessage(window, 0x0201, 1, point);
        SendMessage(window, 0x0202, 0, point);
    }
    internal static void TypeCharacter(nint window, char value)
    {
        nint focus = GetFocus();
        if (focus == 0 || GetAncestor(focus, 2) != window) throw new InvalidOperationException("Keyboard focus left the owned composition view.");
        SendMessage(focus, 0x0102, value, 1);
    }
    internal static nint ParentOf(nint window) => GetParent(window);
    internal static bool WindowExists(nint window) => IsWindow(window);

    private static unsafe void Run(nint owner, nint target, string[] paths, bool leave, uint expectedEffect, Task? beforeDrop = null)
    {
        Check(GetCursorPos(out Point previous));
        Point destination = Center(target);
        nint sourceWindow = CreateWindow(8, "BUTTON", "Owned drag source", 0x90000000, destination.X - 170, destination.Y, 90, 60, owner, 0, 0, 0);
        if (sourceWindow == 0) throw new InvalidOperationException("Could not create owned drag source.");
        Point start = Center(sourceWindow);
        var source = new DragSource();
        void* sourcePointer = ComInterfaceMarshaller<ISmokeDropSource>.ConvertToUnmanaged(source);
        nint data = 0;
        try
        {
            Check(SetWindowPos(GetAncestor(owner, 2), -1, 0, 0, 0, 0, 0x13));
            Check(SetWindowPos(sourceWindow, -1, 0, 0, 0, 0, 0x13));
            Check(SetWindowPos(target, -1, 0, 0, 0, 0, 0x13));
            if (WindowFromPoint(destination) != target) throw new InvalidOperationException("Synthetic native drag target was covered.");
            Check(SetCursorPos(start.X, start.Y));
            data = CreateData(paths);
            Task driver = DrivePointer(source, start, destination, leave, expectedEffect, beforeDrop);
            int result = DoDragDrop(data, (nint)sourcePointer, 1, out uint effect);
            driver.GetAwaiter().GetResult();
            if (result != (leave ? CancelResult : DropResult) || (!leave && effect != expectedEffect))
                throw new InvalidOperationException($"Native drag result {result:x}/{effect}, expected effect {expectedEffect}.");
        }
        finally
        {
            if (data != 0) Marshal.Release(data);
            ComInterfaceMarshaller<ISmokeDropSource>.Free(sourcePointer);
            DestroyWindow(sourceWindow);
            SetWindowPos(GetAncestor(owner, 2), -2, 0, 0, 0, 0, 0x13);
            SetCursorPos(previous.X, previous.Y);
        }
    }

    private static Task DrivePointer(DragSource source, Point start, Point destination, bool leave, uint expectedEffect, Task? beforeDrop) => Task.Run(async () =>
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task MoveUntilFeedback(Point point, uint expected)
        {
            // Require two matching OLE callbacks after moving, so DragEnter alone
            // cannot masquerade as DragOver, and a stale effect cannot end the drag.
            int matches = 0;
            for (int step = 0; matches < 2; step++)
            {
                int previous = Volatile.Read(ref source.Revision);
                MoveCursor(point.X + (step & 1), point.Y);
                await Task.Delay(15, deadline.Token);
                if (Volatile.Read(ref source.Revision) == previous) continue;
                matches = source.Effect == expected ? matches + 1 : 0;
            }
        }
        try
        {
            await source.Feedback.Task.WaitAsync(deadline.Token);
            await MoveUntilFeedback(destination, leave ? 1u : expectedEffect);
            if (beforeDrop is not null) await beforeDrop.WaitAsync(deadline.Token);
            source.Cancel = leave;
        }
        catch { source.Cancel = true; throw; }
        finally
        {
            Volatile.Write(ref source.Finished, 1);
            MoveCursor(leave ? start.X : destination.X, leave ? start.Y : destination.Y);
        }
    });

    private static void MoveCursor(int x, int y)
    {
        nint previous = SetThreadDpiAwarenessContext(-4);
        try { Check(SetCursorPos(x, y)); }
        finally { if (previous != 0) SetThreadDpiAwarenessContext(previous); }
    }

    private static unsafe nint CreateData(string[] paths)
    {
        nint folder = ILCreateFromPath(Path.GetDirectoryName(paths[0])!);
        nint[] absolute = new nint[paths.Length], relative = new nint[paths.Length];
        try
        {
            if (folder == 0) throw new InvalidOperationException("Owned drag folder was unavailable.");
            for (int index = 0; index < paths.Length; index++)
            {
                absolute[index] = ILCreateFromPath(paths[index]);
                if (absolute[index] == 0) throw new InvalidOperationException("Owned drag file was unavailable.");
                relative[index] = ILFindLastID(absolute[index]);
            }
            fixed (nint* items = relative)
            {
                Check(SHCreateDataObject(folder, (uint)paths.Length, (nint)items, 0, in DataObjectId, out nint data));
                return data;
            }
        }
        finally { if (folder != 0) Marshal.FreeCoTaskMem(folder); foreach (nint item in absolute) if (item != 0) Marshal.FreeCoTaskMem(item); }
    }

    private static Point Center(nint window)
    { Check(GetClientRect(window, out Rect bounds)); Point point = new() { X = bounds.Right / 2, Y = bounds.Bottom / 2 }; Check(ClientToScreen(window, ref point)); return point; }
    private static void Check(int result) { if (result < 0) Marshal.ThrowExceptionForHR(result); }
    private static void Check(bool value) { if (!value) throw new InvalidOperationException("Owned native drag operation failed."); }
    [GeneratedComClass]
    private sealed partial class DragSource : ISmokeDropSource
    {
        internal int Finished;
        internal bool Cancel;
        internal int Revision;
        internal volatile uint Effect;
        internal readonly TaskCompletionSource Feedback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch timeout = Stopwatch.StartNew();
        public int QueryContinueDrag(int escape, uint keys) => escape != 0 || timeout.Elapsed > TimeSpan.FromSeconds(20) ? CancelResult
            : Volatile.Read(ref Finished) != 0 ? Cancel ? CancelResult : DropResult : 0;
        public int GiveFeedback(uint effect)
        {
            Effect = effect;
            Interlocked.Increment(ref Revision);
            Feedback.TrySetResult();
            return 0x40102;
        }
    }
    [GeneratedComClass]
    private sealed partial class ControlTarget : ISmokeDropTarget
    {
        internal int Entered, Dropped;
        public int DragEnter(nint data, uint keys, Point point, ref uint effect) { Entered++; effect &= 1; return 0; }
        public int DragOver(uint keys, Point point, ref uint effect) { effect &= 1; return 0; }
        public int DragLeave() => 0;
        public int Drop(nint data, uint keys, Point point, ref uint effect) { Dropped++; effect &= 1; return 0; }
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    [LibraryImport("shell32.dll")] private static partial int SHCreateDataObject(nint parent, uint count, nint items, nint inner, in Guid iid, out nint value);
    [LibraryImport("shell32.dll", EntryPoint = "ILCreateFromPathW", StringMarshalling = StringMarshalling.Utf16)] private static partial nint ILCreateFromPath(string path);
    [LibraryImport("shell32.dll")] private static partial nint ILFindLastID(nint list);
    [LibraryImport("ole32.dll")] private static partial int OleInitialize(nint reserved);
    [LibraryImport("ole32.dll")] private static partial void OleUninitialize();
    [LibraryImport("ole32.dll")] private static partial int DoDragDrop(nint data, nint source, uint effects, out uint effect);
    [LibraryImport("ole32.dll")] private static partial int RegisterDragDrop(nint window, nint target);
    [LibraryImport("ole32.dll")] private static partial int RevokeDragDrop(nint window);
    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)] private static partial nint CreateWindow(uint exStyle, string type, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetCursorPos(int x, int y);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [LibraryImport("user32.dll")] private static partial nint WindowFromPoint(Point point);
    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")] private static partial nint SendMessage(nint window, uint message, nuint wParam, nint lParam);
    [LibraryImport("user32.dll")] private static partial nint GetFocus();
    [LibraryImport("user32.dll")] private static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32.dll")] private static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32.dll")] private static partial nint SetThreadDpiAwarenessContext(nint context);
    [LibraryImport("user32.dll")] private static partial nint GetParent(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool IsWindow(nint window);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool ClientToScreen(nint window, ref Point point);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetClientRect(nint window, out Rect bounds);
}
[GeneratedComInterface, Guid("00000121-0000-0000-C000-000000000046")]
internal partial interface ISmokeDropSource { [PreserveSig] int QueryContinueDrag(int escape, uint keys); [PreserveSig] int GiveFeedback(uint effect); }
[GeneratedComInterface, Guid("00000122-0000-0000-C000-000000000046")]
internal partial interface ISmokeDropTarget
{
    [PreserveSig] int DragEnter(nint data, uint keys, NativeDragFixture.Point point, ref uint effect);
    [PreserveSig] int DragOver(uint keys, NativeDragFixture.Point point, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int Drop(nint data, uint keys, NativeDragFixture.Point point, ref uint effect);
}
