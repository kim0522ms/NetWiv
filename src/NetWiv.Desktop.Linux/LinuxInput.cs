using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow : IWebViewInputHost
{
    private ExternalDropMode externalDrop;
    private FileDrop? fileDrop;
    private static long nextFileDrop;
    private const string PendingDropKey = "netwiv-pending-file-drop";
    private const string PendingDropWidgetKey = "netwiv-pending-file-drop-widget";
    private const int DragActionCopy = 1 << 1;
    public WebViewInputCapabilities InputCapabilities => WebViewInputCapabilities.Focus
        | WebViewInputCapabilities.FocusEvents | WebViewInputCapabilities.FocusTraversal | WebViewInputCapabilities.DisableExternalDrop | WebViewInputCapabilities.NativeFileDrop;

    private unsafe void InitializeInput(ExternalDropMode mode)
    {
        ValidateDrop(mode);
        externalDrop = mode;
        Signal(_view, "focus-in-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&InputFocusIn);
        Signal(_view, "focus-out-event", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, int>)&InputFocusOut);
        // GTK runs these handlers before WebKit's default drag handlers. Browser mode leaves them untouched.
        Signal(_view, "drag-motion", (nint)(delegate* unmanaged[Cdecl]<nint, nint, int, int, uint, nint, int>)&InputDragMotion);
        Signal(_view, "drag-drop", (nint)(delegate* unmanaged[Cdecl]<nint, nint, int, int, uint, nint, int>)&InputDragDrop);
        Signal(_view, "drag-leave", (nint)(delegate* unmanaged[Cdecl]<nint, nint, uint, nint, void>)&InputDragLeave);
        Signal(_view, "drag-data-received", (nint)(delegate* unmanaged[Cdecl]<nint, nint, int, int, nint, uint, uint, nint, void>)&InputDragData);
    }
    public ValueTask FocusAsync(WebViewFocusDirection direction)
    {
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (direction == WebViewFocusDirection.Programmatic) return Mutate(FocusBrowser);
        return EvaluateAsync(WebKitFocus.Entry(direction), focus: true);
    }
    public ValueTask SetExternalDropModeAsync(ExternalDropMode mode)
    {
        ValidateDrop(mode);
        return Mutate(() => { RevokeFileDrop(); externalDrop = mode; });
    }
    private static void ValidateDrop(ExternalDropMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
    }
    private bool RejectDrop(nint context) => _closed || !_owner.Dispatcher.IsAdmissionOpen || externalDrop == ExternalDropMode.Disabled
        && InputNative.gtk_drag_get_source_widget(context) != _view;
    private bool CaptureFileDrop(nint context) => externalDrop == ExternalDropMode.NativeFiles
        && InputNative.gtk_drag_get_source_widget(context) != _view;

    private sealed class FileDrop(nint context, nint token, long navigation) : IDisposable
    {
        internal readonly nint Context = Native.g_object_ref(context), Token = token;
        internal readonly long Navigation = navigation;
        internal LogicalPoint Position;
        internal uint Time;
        internal string[]? Paths;
        internal bool Leaving, Dropped, Entered, Finished, Revoked;
        public void Dispose() => Native.g_object_unref(Context);
    }

    private void RevokeFileDrop()
    {
        if (fileDrop is not { } drag) return;
        drag.Revoked = true;
        drag.Paths = null;
        drag.Entered = false;
        if (drag.Dropped) RetireFileDrop();
        // Keep at most one native context until leave/drop (or window close). It acts as a tombstone:
        // switching to Browser or navigating cannot reinterpret an already admitted native drag.
    }

    private void RetireFileDrop(bool notifyLeave = false)
    {
        var drag = fileDrop;
        if (drag is null) return;
        fileDrop = null;
        try
        {
            if (drag.Dropped && !drag.Finished) InputNative.gtk_drag_finish(drag.Context, 0, 0, drag.Time);
            if (notifyLeave && drag.Entered) NotifyFileDrop(drag, FileDragKind.Left);
        }
        finally { drag.Dispose(); }
        // A pending selection request keeps only a monotonic native qdata token, never a managed root.
        // Its late response is consumed below even if mode/navigation changed, so WebKit cannot see it.
    }

    private void NotifyFileDrop(FileDrop drag, FileDragKind kind)
    {
        if (!_closed && !drag.Revoked && _owner.Dispatcher.IsAdmissionOpen && drag.Navigation == _navigation && drag.Paths is { } paths)
        {
            var position = drag.Position;
            if (_parent is not null)
            {
                if (ChildNative.gtk_widget_translate_coordinates(_view, _parent._container,
                    (int)position.X, (int)position.Y, out int x, out int y) == 0) return;
                position = new(x, y);
            }
            _callbacks.FileDrag?.Invoke(new(kind, drag.Position, paths) { WindowPosition = position });
        }
    }

    private void CompleteFileDrop(FileDrop drag)
    {
        if (drag.Paths is null) return;
        if (!drag.Entered) { drag.Entered = true; NotifyFileDrop(drag, FileDragKind.Entered); }
        if (!drag.Dropped) { InputNative.gdk_drag_status(drag.Context, DragActionCopy, drag.Time); NotifyFileDrop(drag, FileDragKind.Over); return; }
        NotifyFileDrop(drag, FileDragKind.Dropped);
        drag.Finished = true;
        InputNative.gtk_drag_finish(drag.Context, 1, 0, drag.Time); // Observing paths never deletes source files.
        RetireFileDrop();
    }

    private void ReceiveFileDrop(nint context, int x, int y, uint time, bool dropped)
    {
        if (fileDrop is { } previous && previous.Context != context) RetireFileDrop(true);
        var drag = fileDrop;
        if (drag is null)
        {
            var atom = InputNative.gdk_atom_intern("text/uri-list", 0);
            var targets = InputNative.gdk_drag_context_list_targets(context);
            var offered = false;
            for (var count = 0; targets != 0 && count < 256; count++)
            {
                if (Marshal.ReadIntPtr(targets) == atom) { offered = true; break; }
                targets = Marshal.ReadIntPtr(targets, IntPtr.Size);
            }
            // Only copy semantics are safe for observation. An outstanding retired request must settle
            // before the same native context can begin another query; qdata prevents pointer ABA.
            if (!offered || (InputNative.gdk_drag_context_get_actions(context) & DragActionCopy) == 0
                || InputNative.g_object_get_data(context, PendingDropKey) != 0)
            {
                if (dropped) InputNative.gtk_drag_finish(context, 0, 0, time);
                else InputNative.gdk_drag_status(context, 0, time);
                return;
            }
            var token = checked((nint)Interlocked.Increment(ref nextFileDrop));
            drag = fileDrop = new(context, token, _navigation) { Position = new(x, y), Time = time, Dropped = dropped };
            InputNative.g_object_set_data(context, PendingDropKey, token);
            InputNative.g_object_set_data(context, PendingDropWidgetKey, _view);
            InputNative.gtk_drag_get_data(_view, context, atom, time);
            return;
        }
        drag.Position = new(x, y); drag.Time = time; drag.Leaving = false; drag.Dropped |= dropped;
        CompleteFileDrop(drag);
    }

    private static string[]? ReadFilePaths(nint selection)
    {
        var length = InputNative.gtk_selection_data_get_length(selection);
        if (length <= 0 || length > 1024 * 1024) return null;
        var values = InputNative.gtk_selection_data_get_uris(selection);
        if (values == 0) return null;
        try
        {
            var paths = new List<string>();
            long total = 0;
            for (var i = 0; ; i++)
            {
                var value = Marshal.ReadIntPtr(values, checked(i * IntPtr.Size));
                if (value == 0) return paths.Count == 0 ? null : paths.ToArray();
                if (i >= 1024 || !Uri.TryCreate(Native.Utf8(value), UriKind.Absolute, out var uri)
                    || !uri.IsFile || !string.IsNullOrEmpty(uri.Host) && !uri.IsLoopback) return null;
                var path = uri.LocalPath;
                total += path.Length;
                if (!Path.IsPathFullyQualified(path) || path.Contains('\0') || total > 1024 * 1024) return null;
                paths.Add(path);
            }
        }
        finally { InputNative.g_strfreev(values); }
    }
    private void NotifyInputFocus(bool focused)
    {
        if (!_closed && _owner.Dispatcher.IsAdmissionOpen) _callbacks.WebViewFocusChanged?.Invoke(new(focused));
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InputFocusIn(nint widget, nint ev, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try { host.NotifyInputFocus(true); } catch (Exception error) { host._owner.Fail(error); }
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InputFocusOut(nint widget, nint ev, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try { host.NotifyInputFocus(false); } catch (Exception error) { host._owner.Fail(error); }
        return 0;
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InputDragMotion(nint widget, nint context, int x, int y, uint time, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try
        {
            if (host.fileDrop is { } old && old.Context != context) host.RetireFileDrop();
            if (host.fileDrop is { Revoked: true }) { InputNative.gdk_drag_status(context, 0, time); return 1; }
            if (host.CaptureFileDrop(context) && !host._closed && host._owner.Dispatcher.IsAdmissionOpen)
            { host.ReceiveFileDrop(context, x, y, time, false); return 1; }
            if (!host.RejectDrop(context)) return 0;
            InputNative.gdk_drag_status(context, 0, time);
            return 1;
        }
        catch (Exception error) { host._owner.Fail(error); return 1; }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int InputDragDrop(nint widget, nint context, int x, int y, uint time, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try
        {
            if (host.fileDrop is { } old && old.Context != context) host.RetireFileDrop();
            if (host.fileDrop is { Revoked: true })
            {
                InputNative.gtk_drag_finish(context, 0, 0, time);
                host.RetireFileDrop();
                return 1;
            }
            if (host.CaptureFileDrop(context) && !host._closed && host._owner.Dispatcher.IsAdmissionOpen)
            { host.ReceiveFileDrop(context, x, y, time, true); return 1; }
            if (!host.RejectDrop(context)) return 0;
            InputNative.gtk_drag_finish(context, 0, 0, time);
            return 1;
        }
        catch (Exception error) { host._owner.Fail(error); return 1; }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void InputDragLeave(nint widget, nint context, uint time, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try
        {
            if (host.CaptureFileDrop(context)) InputNative.g_signal_stop_emission_by_name(widget, "drag-leave");
            if (host.fileDrop is not { } drag || drag.Context != context) return;
            drag.Leaving = true;
            // GTK also emits leave immediately before drop. Defer retirement so that drop can claim it.
            host._owner.Dispatcher.PostSystem(() =>
            {
                if (ReferenceEquals(host.fileDrop, drag) && drag.Leaving && !drag.Dropped) host.RetireFileDrop(true);
            });
        }
        catch (Exception error) { host._owner.Fail(error); }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void InputDragData(nint widget, nint context, int x, int y, nint selection, uint info, uint time, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var host = Target(data);
        try
        {
            var token = InputNative.g_object_get_data(context, PendingDropKey);
            if (token != 0 && InputNative.g_object_get_data(context, PendingDropWidgetKey) == widget)
            {
                InputNative.g_object_set_data(context, PendingDropKey, 0);
                InputNative.g_object_set_data(context, PendingDropWidgetKey, 0);
                InputNative.g_signal_stop_emission_by_name(widget, "drag-data-received");
                if (host.fileDrop is not { } drag || drag.Context != context || drag.Token != token) return;
                if (drag.Revoked) return;
                if (host._closed || !host._owner.Dispatcher.IsAdmissionOpen || drag.Navigation != host._navigation
                    || host.externalDrop != ExternalDropMode.NativeFiles) { host.RevokeFileDrop(); return; }
                drag.Paths = ReadFilePaths(selection);
                if (drag.Paths is null)
                {
                    InputNative.gdk_drag_status(context, 0, time);
                    host.RetireFileDrop();
                }
                else host.CompleteFileDrop(drag);
                return;
            }
            if (host.CaptureFileDrop(context))
            { InputNative.g_signal_stop_emission_by_name(widget, "drag-data-received"); return; }
            if (!host.RejectDrop(context)) return;
            InputNative.g_signal_stop_emission_by_name(widget, "drag-data-received");
            InputNative.gtk_drag_finish(context, 0, 0, time);
        }
        catch (Exception error) { host._owner.Fail(error); }
    }
}
internal static partial class InputNative
{
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_widget_grab_focus(nint widget);
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_drag_get_data(nint widget, nint context, nint atom, uint time);
    [LibraryImport("libgtk-3.so.0")] internal static partial int gtk_selection_data_get_length(nint selection);
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_selection_data_get_uris(nint selection);
    [LibraryImport("libglib-2.0.so.0")] internal static partial void g_strfreev(nint values);
    [LibraryImport("libgdk-3.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gdk_atom_intern(string name, int onlyIfExists);
    [LibraryImport("libgdk-3.so.0")] internal static partial nint gdk_drag_context_list_targets(nint context);
    [LibraryImport("libgdk-3.so.0")] internal static partial int gdk_drag_context_get_actions(nint context);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial nint g_object_get_data(nint obj, string key);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial void g_object_set_data(nint obj, string key, nint value);
    [LibraryImport("libgtk-3.so.0")] internal static partial nint gtk_drag_get_source_widget(nint context);
    [LibraryImport("libgdk-3.so.0")] internal static partial void gdk_drag_status(nint context, int action, uint time);
    [LibraryImport("libgtk-3.so.0")] internal static partial void gtk_drag_finish(nint context, int success, int delete, uint time);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] internal static partial void g_signal_stop_emission_by_name(nint obj, string signal);
}
