using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow
{
    private readonly HashSet<PrintRequest> printRequests = [];
    public async ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog)
    {
        if (dialog != WebViewPrintDialog.System) throw new NotSupportedException("WebKitGTK provides the GTK system print dialog.");
        var completion = await _owner.Dispatcher.InvokeAsync(() =>
        {
            EnsureLive();
            var request = new PrintRequest(this);
            printRequests.Add(request);
            try { request.Show(); }
            catch { request.Complete(); throw; }
            return request.Completion.Task;
        });
        await completion.ConfigureAwait(false);
    }
    private void ClosePrintDialogs()
    {
        foreach (var request in printRequests.ToArray())
            if (request.Dialog != 0) request.Complete();
    }
    private sealed class PrintRequest(LinuxWindow host)
    {
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal nint Dialog;
        private nint operation, root;
        private ulong response, finished, failed;
        private Exception? failure;
        private bool counted;
        internal unsafe void Show()
        {
            operation = PrintNative.webkit_print_operation_new(host._view);
            Dialog = Native.g_object_ref_sink(PrintNative.gtk_print_unix_dialog_new("Print", host._window));
            if (operation == 0 || Dialog == 0) throw new InvalidOperationException("GTK could not create the print dialog.");
            root = CreateRoot(this);
            response = Native.g_signal_connect_data(Dialog, "response", (nint)(delegate* unmanaged[Cdecl]<nint, int, nint, void>)&PrintResponse, root, 0, 0);
            finished = Native.g_signal_connect_data(operation, "finished", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&PrintFinished, root, 0, 0);
            failed = Native.g_signal_connect_data(operation, "failed", (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&PrintFailed, root, 0, 0);
            if (response == 0 || finished == 0 || failed == 0) throw new InvalidOperationException("GTK rejected print lifetime tracking.");
            host._owner.BeginNativeOperation(); counted = true;
            FeatureNative.gtk_widget_show(Dialog);
        }
        internal void Respond(int result)
        {
            if (Dialog == 0) return;
            if (result != -5 || host._closed) { Complete(); return; }
            var settings = PrintNative.gtk_print_unix_dialog_get_settings(Dialog);
            try
            {
                PrintNative.webkit_print_operation_set_print_settings(operation, settings);
                var setup = PrintNative.gtk_print_unix_dialog_get_page_setup(Dialog);
                if (setup != 0) PrintNative.webkit_print_operation_set_page_setup(operation, setup);
                DestroyDialog();
                PrintNative.webkit_print_operation_print(operation);
            }
            catch (Exception error) { failure = error; Complete(); }
            finally { if (settings != 0) Native.g_object_unref(settings); }
        }
        private void DestroyDialog()
        {
            if (Dialog == 0) return;
            if (response != 0) Native.g_signal_handler_disconnect(Dialog, response);
            Native.gtk_widget_destroy(Dialog); Native.g_object_unref(Dialog); Dialog = 0;
        }
        internal void Complete()
        {
            if (!host.printRequests.Remove(this)) return;
            DestroyDialog();
            if (operation != 0)
            {
                if (finished != 0) Native.g_signal_handler_disconnect(operation, finished);
                if (failed != 0) Native.g_signal_handler_disconnect(operation, failed);
                Native.g_object_unref(operation); operation = 0;
            }
            if (root != 0) { FreeRoot(root); root = 0; }
            if (counted) host._owner.EndNativeOperation();
            if (failure is { } error) Completion.TrySetException(error); else Completion.TrySetResult();
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void PrintResponse(nint dialog, int result, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var request = (PrintRequest)GCHandle.FromIntPtr(data).Target!;
            try { request.hostDispatcher.PostSystem(() => request.Respond(result)); }
            catch (Exception error) { request.failure = error; request.Complete(); }
        }
        private QueuedUiDispatcher hostDispatcher => host._owner.Dispatcher;
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void PrintFinished(nint operation, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var request = (PrintRequest)GCHandle.FromIntPtr(data).Target!;
            try { request.hostDispatcher.PostSystem(request.Complete); }
            catch (Exception error) { request.failure = error; request.Complete(); }
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void PrintFailed(nint operation, nint error, nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var request = (PrintRequest)GCHandle.FromIntPtr(data).Target!;
            request.failure = new IOException("The native print operation failed.");
        }
    }
}
internal static partial class PrintNative
{
    private const string WebKit = "libwebkit2gtk-4.1.so.0", Gtk = "libgtk-3.so.0";
    [LibraryImport(WebKit)] internal static partial nint webkit_print_operation_new(nint view);
    [LibraryImport(WebKit)] internal static partial void webkit_print_operation_set_print_settings(nint operation, nint settings);
    [LibraryImport(WebKit)] internal static partial void webkit_print_operation_set_page_setup(nint operation, nint setup);
    [LibraryImport(WebKit)] internal static partial void webkit_print_operation_print(nint operation);
    [LibraryImport(Gtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint gtk_print_unix_dialog_new(string title, nint parent);
    [LibraryImport(Gtk)] internal static partial nint gtk_print_unix_dialog_get_settings(nint dialog);
    [LibraryImport(Gtk)] internal static partial nint gtk_print_unix_dialog_get_page_setup(nint dialog);
}
