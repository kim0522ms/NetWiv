using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop;

internal static partial class InputChecks
{
    internal static async Task RunAsync(DesktopSession session, DesktopWindow parent, DesktopWebView view, Func<string, Task<string>> evaluate)
    {
        var capabilities = await view.GetInputCapabilitiesAsync();
        if ((capabilities & (WebViewInputCapabilities.Focus | WebViewInputCapabilities.FocusEvents | WebViewInputCapabilities.DisableExternalDrop))
            != (WebViewInputCapabilities.Focus | WebViewInputCapabilities.FocusEvents | WebViewInputCapabilities.DisableExternalDrop))
            throw new InvalidOperationException("GTK input capabilities are missing.");
        var focused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void FocusChanged(WebViewFocusChangedEvent change) { if (change.Focused) focused.TrySetResult(); }
        view.FocusChanged += FocusChanged;
        try
        {
            await parent.FocusAsync();
            // X11 activation is asynchronous even when the window manager is not the test fixture.
            if (((await parent.GetCapabilitiesAsync()) & WindowCapabilities.Focusable) != 0)
            {
                for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit && !(await parent.GetSnapshotAsync()).Focused;) await Task.Delay(10);
                if (!(await parent.GetSnapshotAsync()).Focused) throw new TimeoutException("The X11 window manager did not activate the parent.");
            }
            await view.FocusAsync();
            await view.FocusAsync(WebViewFocusDirection.Next);
            var widget = await session.Dispatcher.InvokeAsync(() => gtk_window_get_focus(((INativeWindowHandle)parent.Host).Handle));
            if (widget == 0 || await session.Dispatcher.InvokeAsync(() => g_type_check_instance_is_a(widget, webkit_web_view_get_type())) == 0)
                throw new InvalidOperationException("The native GTK keyboard target is not the requested WebView.");
            if (Environment.GetEnvironmentVariable("NETWIV_TEST_OWNED_X11") == "1")
            {
                await focused.Task.Observed();
                await VerifyDragAsync(session, view, widget, evaluate);
                Console.WriteLine("PASS: native GTK focus events and owned X11 Browser/Disabled/NativeFiles drag routing, ordered host paths and revocation");
            }
            else Console.WriteLine("PASS: native GTK WebView keyboard target (external drag requires owned X11 fixture)");
            if ((capabilities & WebViewInputCapabilities.NativeFileDrop) == 0) throw new InvalidOperationException("GTK native file-drop capability is missing.");
            await view.SetExternalDropModeAsync(ExternalDropMode.Browser);
        }
        finally { view.FocusChanged -= FocusChanged; }
    }

    private static async Task VerifyDragAsync(DesktopSession session, DesktopWebView view, nint target, Func<string, Task<string>> evaluate)
    {
        var directory = Path.Combine(Path.GetTempPath(), "netwiv-drag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var files = new[] { Path.Combine(directory, "synthetic.txt"), Path.Combine(directory, "공백 file.txt") };
        foreach (var file in files) await File.WriteAllTextAsync(file, "Synthetic drag fixture");
        DragSource? source = null;
        try
        {
            source = await session.Dispatcher.InvokeAsync(() => new DragSource(files.Select(file => new Uri(file).AbsoluteUri).ToArray()));
            await evaluate("this.syntheticDrops=0;this.entered=false;this.over=false;document.body.style.minHeight='100vh';addEventListener('dragenter',()=>this.entered=true);addEventListener('dragover',e=>{e.preventDefault();this.over=true;});addEventListener('drop',e=>{e.preventDefault();this.syntheticDrops++;});true");
            await view.SetExternalDropModeAsync(ExternalDropMode.Disabled);
            await source.DragAsync(session, target);
            await session.Dispatcher.InvokeAsync(() => true);
            if (await evaluate("String(this.entered||this.over||this.syntheticDrops!==0)") != "false") throw new InvalidOperationException("A disabled external drop reached WebKit.");
            await view.SetExternalDropModeAsync(ExternalDropMode.Browser);
            await source.DragAsync(session, target, browserOver: async () => await evaluate("String(this.entered&&this.over)") == "true");
            for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit;)
            {
                if (await evaluate("String(this.syntheticDrops)") == "1") break;
                await Task.Delay(25);
            }
            if (await evaluate("String(this.syntheticDrops)") != "1") throw new TimeoutException("Browser external-drop handling did not resume after Disabled.");

            var events = new System.Collections.Concurrent.ConcurrentQueue<FileDragEvent>();
            using var changed = new SemaphoreSlim(0);
            void FileDrag(FileDragEvent change)
            {
                events.Enqueue(change);
                changed.Release();
            }
            view.FileDrag += FileDrag;
            try
            {
                await view.SetExternalDropModeAsync(ExternalDropMode.NativeFiles);
                await source.DragAsync(session, target, hovering: () => WaitFor(FileDragKind.Over));
                await WaitFor(FileDragKind.Dropped);
                if (source.SelectedAction != 2) throw new InvalidOperationException("NativeFiles did not negotiate GDK_ACTION_COPY.");
                var captured = events.ToArray();
                var expectedPosition = await session.Dispatcher.InvokeAsync(() => new LogicalPoint(gtk_widget_get_allocated_width(target) / 2, gtk_widget_get_allocated_height(target) / 2));
                var dropped = captured.Single(item => item.Kind == FileDragKind.Dropped);
                if (captured[0].Kind != FileDragKind.Entered || !captured.Any(item => item.Kind == FileDragKind.Over)
                    || captured.Count(item => item.Kind == FileDragKind.Dropped) != 1
                    || captured.Any(item => !item.Paths.SequenceEqual(files) || item.Position.X < 0 || item.Position.Y < 0)
                    || Math.Abs(dropped.Position.X - expectedPosition.X) > 1 || Math.Abs(dropped.Position.Y - expectedPosition.Y) > 1)
                    throw new InvalidOperationException("Native file drag did not preserve event order, logical position or exact ordered Unicode paths.");
                if (await evaluate("String(this.syntheticDrops)") != "1") throw new InvalidOperationException("NativeFiles leaked a file drop into WebKit.");

                events.Clear();
                await source.DragAsync(session, target, hovering: () => WaitFor(FileDragKind.Entered), leaving: () => WaitFor(FileDragKind.Left));
                if (events.Any(item => item.Kind == FileDragKind.Dropped)) throw new InvalidOperationException("Leaving the WebView completed a native file drop.");

                events.Clear();
                await source.DragAsync(session, target, hovering: async () =>
                {
                    await WaitFor(FileDragKind.Entered);
                    await view.SetExternalDropModeAsync(ExternalDropMode.Browser);
                    events.Clear();
                });
                await session.Dispatcher.InvokeAsync(() => true);
                if (!events.IsEmpty || await evaluate("String(this.syntheticDrops)") != "1")
                    throw new InvalidOperationException("Changing drop mode did not revoke the active native drag.");

                await view.SetExternalDropModeAsync(ExternalDropMode.NativeFiles);
                var originalSource = (await view.GetSnapshotAsync()).Source!;
                var originalNonce = await evaluate("this.__NETWIV_DOCUMENT_NONCE__");
                events.Clear();
                await source.DragAsync(session, target, hovering: async () =>
                {
                    await WaitFor(FileDragKind.Entered);
                    await view.NavigateAsync(originalSource);
                    var replaced = false;
                    for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit;)
                    {
                        try
                        {
                            if (await evaluate("document.readyState==='complete'?this.__NETWIV_DOCUMENT_NONCE__:''") is { Length: 64 } nonce && nonce != originalNonce)
                            { replaced = true; break; }
                        }
                        catch (OperationCanceledException) { }
                        await Task.Delay(25);
                    }
                    if (!replaced) throw new TimeoutException("The native drag navigation did not replace its document.");
                    events.Clear();
                });
                await session.Dispatcher.InvokeAsync(() => true);
                if (!events.IsEmpty) throw new InvalidOperationException("Navigation reactivated a revoked native file drag.");
            }
            finally { view.FileDrag -= FileDrag; }

            async Task WaitFor(FileDragKind kind)
            {
                using var deadline = new CancellationTokenSource(Observation.Limit);
                try
                {
                    while (!events.Any(item => item.Kind == kind)) await changed.WaitAsync(deadline.Token);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("Native GTK file-drag event was not delivered: " + kind);
                }
            }
        }
        finally
        {
            if (source is not null) await session.Dispatcher.InvokeSystemAsync(() => { source.Dispose(); return true; });
            Directory.Delete(directory, true);
        }
    }
    private sealed class DragSource : IDisposable
    {
        private nint window, widget, root;
        private ulong dataSignal, endSignal, beginSignal, pressSignal;
        private readonly string[] uris;
        private Exception? failure;
        private TaskCompletionSource? ended;
        private TaskCompletionSource? began;
        private TaskCompletionSource? pressed;
        internal int SelectedAction { get; private set; }
        private int lastPressType;
        internal unsafe DragSource(string[] uris)
        {
            this.uris = uris;
            window = g_object_ref_sink(gtk_window_new(0));
            root = GCHandle.ToIntPtr(GCHandle.Alloc(this));
            try
            {
                gtk_window_set_title(window, "Synthetic drag source"); gtk_window_set_default_size(window, 100, 80);
                gtk_window_move(window, 400, 400);
                widget = gtk_event_box_new(); gtk_container_add(window, widget);
                var text = Marshal.StringToCoTaskMemUTF8("text/uri-list");
                try { var entry = new TargetEntry { Target = text }; gtk_drag_source_set(widget, 1 << 8, (nint)(&entry), 1, 2); } // GDK_ACTION_COPY
                finally { Marshal.FreeCoTaskMem(text); }
                dataSignal = g_signal_connect_data(widget, "drag-data-get", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, uint, uint, nint, void>)&Data, root, 0, 0);
                if (dataSignal == 0) throw new InvalidOperationException("The synthetic drag source could not own its data callback.");
                endSignal = g_signal_connect_data(widget, "drag-end", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&End, root, 0, 0);
                if (endSignal == 0) throw new InvalidOperationException("The synthetic drag source could not own its completion callback.");
                beginSignal = g_signal_connect_data(widget, "drag-begin", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&Begin, root, 0, 0);
                if (beginSignal == 0) throw new InvalidOperationException("The synthetic drag source could not own its start callback.");
                pressSignal = g_signal_connect_data(widget, "button-press-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&Press, root, 0, 0);
                gtk_widget_show_all(window);
            }
            catch { Dispose(); throw; }
        }
        internal async Task DragAsync(DesktopSession session, nint target, Func<Task<bool>>? browserOver = null, Func<Task>? hovering = null, Func<Task>? leaving = null)
        {
            await session.Dispatcher.InvokeAsync(() => { gtk_window_present(gtk_widget_get_toplevel(target)); gtk_window_present(window); return true; });
            using var deadline = new CancellationTokenSource(Observation.Limit);
            while (!await session.Dispatcher.InvokeAsync(() => gtk_widget_get_mapped(widget) != 0 && gtk_widget_get_mapped(target) != 0))
                await Task.Delay(10, deadline.Token);
            var completion = ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var beginning = began = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var press = pressed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            SelectedAction = 0;
            lastPressType = 0;
            Task<(PhysicalPoint from, PhysicalPoint to, nuint source)> Measure() => session.Dispatcher.InvokeAsync(() =>
                (Center(widget), Center(target), gdk_x11_window_get_xid(gtk_widget_get_window(widget)))).AsTask();
            var positions = await Measure();
            var display = XOpenDisplay(null);
            if (display == 0) throw new InvalidOperationException("The owned X11 display is unavailable.");
            try
            {
                XTestFakeMotionEvent(display, -1, positions.from.X - 120, positions.from.Y - 100, 0); XSync(display, 0);
                var foundSource = false;
                // The window manager can place the source after it is mapped. Wait for a stable
                // position and for native hit testing to expose the source before the next press.
                for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < Observation.Limit && !foundSource;)
                {
                    var previous = positions;
                    positions = await Measure();
                    XTestFakeMotionEvent(display, -1, positions.from.X, positions.from.Y, 0); XSync(display, 0);
                    var underPointer = XDefaultRootWindow(display);
                    for (var depth = 0; underPointer != 0 && depth < 32; depth++)
                    {
                        foundSource |= underPointer == positions.source;
                        if (XQueryPointer(display, underPointer, out _, out var child, out _, out _, out _, out _, out _) == 0) break;
                        underPointer = child;
                    }
                    foundSource &= positions == previous;
                    if (!foundSource) await Task.Delay(25);
                }
                if (!foundSource) throw new InvalidOperationException("The owned GTK drag source is occluded at its native center.");
                XTestFakeButtonEvent(display, 1, 1, 0); XSync(display, 0);
                await press.Task.WaitAsync(deadline.Token);
                // Cross GTK's drag threshold within the source, then wait for the
                // real grab before sending a motion to the destination.
                XTestFakeMotionEvent(display, -1, positions.from.X + 40, positions.from.Y, 0); XSync(display, 0);
                try { await beginning.Task.WaitAsync(deadline.Token); }
                catch (OperationCanceledException timeout) { throw new InvalidOperationException("The owned GTK source did not begin dragging; button event type=" + lastPressType, timeout); }
                await session.Dispatcher.InvokeAsync(() => true);
                // WebKit negotiates the offered data asynchronously. A single motion
                // can generate dragenter only. Keep moving until the DOM accepts it.
                if (browserOver is not null)
                {
                    int offset = 10;
                    do
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        XTestFakeMotionEvent(display, -1, positions.to.X + offset, positions.to.Y, 0); XSync(display, 0);
                        offset = -offset;
                    } while (!await browserOver());
                }
                XTestFakeMotionEvent(display, -1, positions.to.X, positions.to.Y, 0); XSync(display, 0);
                await session.Dispatcher.InvokeAsync(() => true);
                if (hovering is not null) await hovering();
                if (leaving is not null)
                {
                    XTestFakeMotionEvent(display, -1, positions.from.X, positions.from.Y, 0); XSync(display, 0);
                    await leaving();
                }
                XTestFakeButtonEvent(display, 1, 0, 0); XSync(display, 0);
                await completion.Task.Observed();
                if (failure is { } error) throw new InvalidOperationException("The synthetic drag source failed.", error);
            }
            finally { XTestFakeButtonEvent(display, 1, 0, 0); XSync(display, 0); XCloseDisplay(display); }
        }
        private static PhysicalPoint Center(nint widget)
        {
            var top = gtk_widget_get_toplevel(widget);
            gtk_widget_translate_coordinates(widget, top, gtk_widget_get_allocated_width(widget) / 2, gtk_widget_get_allocated_height(widget) / 2, out var x, out var y);
            gdk_window_get_origin(gtk_widget_get_window(top), out var rootX, out var rootY);
            return DpiCoordinates.ToPhysical(new LogicalPoint(rootX + x, rootY + y), gtk_widget_get_scale_factor(widget));
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Press(nint widget, nint ev, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var owner = (DragSource)GCHandle.FromIntPtr(data).Target!;
            owner.lastPressType = Marshal.ReadInt32(ev);
            owner.pressed?.TrySetResult();
            return 0;
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Begin(nint widget, nint context, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            ((DragSource)GCHandle.FromIntPtr(data).Target!).began?.TrySetResult();
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void End(nint widget, nint context, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var owner = (DragSource)GCHandle.FromIntPtr(data).Target!;
            owner.SelectedAction = gdk_drag_context_get_selected_action(context);
            owner.ended?.TrySetResult();
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static unsafe void Data(nint widget, nint context, nint selection, uint info, uint time, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var owner = (DragSource)GCHandle.FromIntPtr(data).Target!;
            try
            {
                var values = owner.uris.Select(Marshal.StringToCoTaskMemUTF8).ToArray();
                try
                {
                    var uris = stackalloc nint[values.Length + 1];
                    for (var i = 0; i < values.Length; i++) uris[i] = values[i];
                    uris[values.Length] = 0;
                    gtk_selection_data_set_uris(selection, (nint)uris);
                }
                finally { foreach (var value in values) Marshal.FreeCoTaskMem(value); }
            }
            catch (Exception error) { owner.failure = error; }
        }
        public void Dispose()
        {
            if (dataSignal != 0) { g_signal_handler_disconnect(widget, dataSignal); dataSignal = 0; }
            if (endSignal != 0) { g_signal_handler_disconnect(widget, endSignal); endSignal = 0; }
            if (beginSignal != 0) { g_signal_handler_disconnect(widget, beginSignal); beginSignal = 0; }
            if (pressSignal != 0) { g_signal_handler_disconnect(widget, pressSignal); pressSignal = 0; }
            if (window != 0) { gtk_widget_destroy(window); g_object_unref(window); window = 0; }
            if (root != 0) { GCHandle.FromIntPtr(root).Free(); root = 0; }
        }
    }
    [StructLayout(LayoutKind.Sequential)] private struct TargetEntry { internal nint Target; internal uint Flags, Info; }
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_get_focus(nint window);
    [LibraryImport("libwebkit2gtk-4.1.so.0")] private static partial nuint webkit_web_view_get_type();
    [LibraryImport("libgobject-2.0.so.0")] private static partial int g_type_check_instance_is_a(nint instance, nuint type);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_object_ref_sink(nint instance);
    [LibraryImport("libgobject-2.0.so.0")] private static partial void g_object_unref(nint instance);
    [LibraryImport("libgobject-2.0.so.0")] private static partial void g_signal_handler_disconnect(nint instance, ulong signal);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial ulong g_signal_connect_data(nint obj, string signal, nint callback, nint data, nint destroy, int flags);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_new(int type);
    [LibraryImport("libgtk-3.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial void gtk_window_set_title(nint window, string title);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_window_set_default_size(nint window, int width, int height);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_window_move(nint window, int x, int y);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_window_present(nint window);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_event_box_new();
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_container_add(nint container, nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_drag_source_set(nint widget, int buttons, nint targets, int count, int actions);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_widget_show_all(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial void gtk_widget_destroy(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_selection_data_set_uris(nint selection, nint uris);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_widget_get_toplevel(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_widget_get_window(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_translate_coordinates(nint widget, nint destination, int x, int y, out int translatedX, out int translatedY);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_allocated_width(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_allocated_height(nint widget);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_scale_factor(nint widget);
    [LibraryImport("libgdk-3.so.0")] private static partial int gdk_window_get_origin(nint window, out int x, out int y);
    [LibraryImport("libgdk-3.so.0")] private static partial int gdk_drag_context_get_selected_action(nint context);
    [LibraryImport("libgdk-3.so.0")] private static partial nuint gdk_x11_window_get_xid(nint window);
    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)] private static partial nint XOpenDisplay(string? display);
    [LibraryImport("libX11.so.6")] private static partial int XCloseDisplay(nint display);
    [LibraryImport("libgtk-3.so.0")] private static partial int gtk_widget_get_mapped(nint widget);
    [LibraryImport("libX11.so.6")] private static partial int XSync(nint display, int discard);
    [LibraryImport("libX11.so.6")] private static partial nuint XDefaultRootWindow(nint display);
    [LibraryImport("libX11.so.6")] private static partial int XQueryPointer(nint display, nuint window, out nuint root, out nuint child, out int rootX, out int rootY, out int x, out int y, out uint mask);
    [LibraryImport("libXtst.so.6")] private static partial int XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);
    [LibraryImport("libXtst.so.6")] private static partial int XTestFakeButtonEvent(nint display, uint button, int press, nuint delay);
}
