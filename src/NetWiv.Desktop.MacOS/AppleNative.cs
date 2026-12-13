using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.MacOS;

internal static unsafe partial class AppleNative
{
    private const string Library = "netwiv-apple";
    static AppleNative() => AppleLibrary.Configure(typeof(AppleNative).Assembly);

    [LibraryImport(Library, EntryPoint = "nw_apple_abi_version")]
    internal static partial uint AbiVersion();
    [LibraryImport(Library, EntryPoint = "nw_apple_is_main_thread")]
    internal static partial int IsMainThread();
    [LibraryImport(Library, EntryPoint = "nw_apple_application_create")]
    internal static partial nint ApplicationCreate(delegate* unmanaged[Cdecl]<nint, void> callback,
        delegate* unmanaged[Cdecl]<nint, int, nuint, nint, void> events, nint context);
    [LibraryImport(Library, EntryPoint = "nw_apple_application_run")]
    internal static partial int ApplicationRun(nint application);
    [LibraryImport(Library, EntryPoint = "nw_apple_application_wake")]
    internal static partial void ApplicationWake(nint application);
    [LibraryImport(Library, EntryPoint = "nw_apple_application_stop")]
    internal static partial void ApplicationStop(nint application);
    [LibraryImport(Library, EntryPoint = "nw_apple_application_release")]
    internal static partial void ApplicationRelease(nint application);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_create", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint WindowCreate(string title, int width, int height, int visible,
        string script, nint browserContext, delegate* unmanaged[Cdecl]<nint, int, nint, nint, int, nint, void> callback, nint context);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_handle")]
    internal static partial nint WindowHandle(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_title", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int WindowTitle(nint window, string title);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_bounds")]
    internal static partial int WindowBounds(nint window, int width, int height);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_show")]
    internal static partial int WindowShow(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_focus")]
    internal static partial int WindowFocus(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_activate_application")]
    internal static partial int WindowActivateApplication(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_focus")]
    internal static partial int WebViewFocus(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_policies")]
    internal static partial int WebViewPolicies(nint window, int javascript, int zoomKeys, int inspectable);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_drop_mode")]
    internal static partial int WebViewDropMode(nint window, int mode);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_focusable")]
    internal static partial int WindowFocusable(nint window, int focusable);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_navigate", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int WindowNavigate(nint window, string uri);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_navigation_generation")]
    internal static partial ulong WindowNavigationGeneration(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_evaluate", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int WindowEvaluate(nint window, string script);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_evaluate")]
    internal static partial int WindowEvaluateUtf8(nint window, byte* script);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_evaluate_boolean", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int WindowEvaluateBoolean(nint window, string script, ulong request);
    [LibraryImport(Library, EntryPoint = "nw_apple_binary_activate", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int BinaryActivate(nint window, string nonce, string epoch, string capability, string challenge, string source);
    [LibraryImport(Library, EntryPoint = "nw_apple_binary_offer", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int BinaryOffer(nint window, ulong operation, string nonce, string epoch,
        byte* request, nuint requestLength, long sequence, byte* bytes, nuint length);
    [LibraryImport(Library, EntryPoint = "nw_apple_binary_cancel")]
    internal static partial void BinaryCancel(nint window, ulong operation);
    [LibraryImport(Library, EntryPoint = "nw_apple_binary_clear")]
    internal static partial void BinaryClear(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_release")]
    internal static partial int WindowRelease(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_object_retain")]
    internal static partial void ObjectRetain(nint value);
    [LibraryImport(Library, EntryPoint = "nw_apple_object_release")]
    internal static partial void ObjectRelease(nint value);
    [LibraryImport(Library, EntryPoint = "nw_apple_task_method")]
    internal static partial nint TaskMethod(nint task);
    [LibraryImport(Library, EntryPoint = "nw_apple_task_headers")]
    internal static partial nint TaskHeaders(nint task);
    [LibraryImport(Library, EntryPoint = "nw_apple_string_free")]
    internal static partial void StringFree(nint value);
    [LibraryImport(Library, EntryPoint = "nw_apple_task_body")]
    internal static partial nint TaskBody(nint task, out nuint length, out int hasStream);
    [LibraryImport(Library, EntryPoint = "nw_apple_task_body_stream")]
    internal static partial nint TaskBodyStream(nint task);
    [LibraryImport(Library, EntryPoint = "nw_apple_body_read")]
    internal static partial nint BodyRead(nint body, byte* buffer, nuint count);
    [LibraryImport(Library, EntryPoint = "nw_apple_body_close")]
    internal static partial void BodyClose(nint body);
    [LibraryImport(Library, EntryPoint = "nw_apple_task_response", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int TaskResponse(nint task, int status, string contentType, string headers);
    [LibraryImport(Library, EntryPoint = "nw_apple_task_data")]
    internal static partial int TaskData(nint task, byte* data, nuint length);
    [LibraryImport(Library, EntryPoint = "nw_apple_task_finish")]
    internal static partial int TaskFinish(nint task);
    [LibraryImport(Library, EntryPoint = "nw_apple_task_fail")]
    internal static partial int TaskFail(nint task);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_snapshot_get")]
    internal static partial int WindowSnapshot(nint window, out WindowStateData snapshot);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_position")]
    internal static partial int WindowPosition(nint window, int x, int y);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_client_size")]
    internal static partial int WindowClientSize(nint window, double width, double height);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_constraints")]
    internal static partial int WindowConstraints(nint window, double minimumWidth, double minimumHeight, double maximumWidth, double maximumHeight);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_state")]
    internal static partial int WindowState(nint window, int state);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_visible")]
    internal static partial int WindowVisible(nint window, int visible);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_decorated")]
    internal static partial int WindowDecorated(nint window, int decorated);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_resizable")]
    internal static partial int WindowResizable(nint window, int resizable);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_topmost")]
    internal static partial int WindowTopmost(nint window, int topmost);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_enabled")]
    internal static partial int WindowEnabled(nint window, int enabled);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_center")]
    internal static partial int WindowCenter(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_effect")]
    internal static partial int WindowEffect(nint window, int effect);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_snapshot_get")]
    internal static partial int WebViewSnapshot(nint window, out WebViewStateData snapshot);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_history")]
    internal static partial int WebViewHistory(nint window, int operation);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_zoom")]
    internal static partial int WebViewZoom(nint window, double factor);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_clear_data")]
    internal static partial int WebViewClearData(nint window, int kinds, ulong operation);
    [LibraryImport(Library, EntryPoint = "nw_apple_application_visible")]
    internal static partial int ApplicationVisible(int visible);
    [LibraryImport(Library, EntryPoint = "nw_apple_monitor_count")]
    internal static partial int MonitorCount();
    [LibraryImport(Library, EntryPoint = "nw_apple_monitor_get")]
    internal static partial int MonitorGet(int index, out MonitorData monitor);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_monitor")]
    internal static partial uint WindowMonitor(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_context_create", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint ContextCreate(int ephemeral, string identifier);
    [LibraryImport(Library, EntryPoint = "nw_apple_context_proxy", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ContextProxy(nint context, string host, string port, int kind);
    [LibraryImport(Library, EntryPoint = "nw_apple_bundle_identifier")]
    internal static partial nint BundleIdentifier();
    [LibraryImport(Library, EntryPoint = "nw_apple_child_create", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint ChildCreate(nint parent, double x, double y, double width, double height, string script,
        nint browserContext, delegate* unmanaged[Cdecl]<nint, int, nint, nint, int, nint, void> callback, nint context);
    [LibraryImport(Library, EntryPoint = "nw_apple_child_bounds")]
    internal static partial int ChildBounds(nint child, double x, double y, double width, double height);
    [LibraryImport(Library, EntryPoint = "nw_apple_child_visible")]
    internal static partial int ChildVisible(nint child, int visible);
    [LibraryImport(Library, EntryPoint = "nw_apple_child_reparent")]
    internal static partial int ChildReparent(nint child, nint parent, double x, double y, double width, double height);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_cursor")]
    internal static partial int WindowCursor(nint window, int icon);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_cursor_visible")]
    internal static partial int WindowCursorVisible(nint window, int visible);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_cursor_position")]
    internal static partial int WindowCursorPosition(nint window, int x, int y);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_cursor_lock")]
    internal static partial int WindowCursorLock(nint window, int locked);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_hit_test")]
    internal static partial int WindowHitTest(nint window, int visible);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_move_drag")]
    internal static partial int WindowMoveDrag(nint window);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_attention")]
    internal static partial int WindowAttention(nint window, int critical, int requested);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_badge", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int WindowBadge(nint window, string? text);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_workspaces")]
    internal static partial int WindowWorkspaces(nint window, int all);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_titlebar")]
    internal static partial int WindowTitlebar(nint window, int style);
    [LibraryImport(Library, EntryPoint = "nw_apple_window_owner")]
    internal static partial int WindowOwner(nint window, nint parent);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_user_agent", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int WebViewUserAgent(nint window, string? userAgent);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_background")]
    internal static partial int WebViewBackground(nint window, byte red, byte green, byte blue, byte alpha);
    [LibraryImport(Library, EntryPoint = "nw_apple_webview_print")]
    internal static partial int WebViewPrint(nint window);

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowStateData
    {
        internal double X, Y, OuterWidth, OuterHeight, ClientWidth, ClientHeight, Scale;
        internal int State, Visible, Focused, Decorated, Resizable, Topmost, Enabled, Focusable;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct WebViewStateData
    {
        internal double Zoom;
        internal int Loading, CanGoBack, CanGoForward;
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorData
    {
        internal uint Identifier;
        internal int Primary;
        internal double X, Y, Width, Height, WorkX, WorkY, WorkWidth, WorkHeight, Scale;
    }
}
