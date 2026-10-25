using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Services;

// The exported Wayland handle is retained only while the portal's consent dialog is pending.
internal sealed class LinuxPortalParent(IUiDispatcher dispatcher) : IAsyncDisposable
{
    private readonly TaskCompletionSource<string> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private nint window, widget, root;
    private ulong destroyed;
    private CancellationTokenRegistration cancellation;
    private bool disposed;
    internal string Value { get; private set; } = "";
    internal static async Task<LinuxPortalParent> ExportAsync(IUiDispatcher dispatcher, INativeWindowHandle? parent, CancellationToken token)
    {
        var exported = new LinuxPortalParent(dispatcher);
        try
        {
            await dispatcher.InvokeAsync(() => { exported.Start(parent, token); return true; }, token).ConfigureAwait(false);
            exported.Value = await exported.completion.Task.ConfigureAwait(false);
            return exported;
        }
        catch { await exported.DisposeAsync().ConfigureAwait(false); throw; }
    }
    private unsafe void Start(INativeWindowHandle? parent, CancellationToken token)
    {
        if (parent is null) { completion.TrySetResult(""); return; }
        if (parent.Platform != "gtk3" || parent.Handle == 0) throw new ArgumentException("A live GTK parent is required.", nameof(parent));
        var native = LinuxMenuNative.gtk_widget_get_window(parent.Handle);
        if (native == 0) throw new InvalidOperationException("The portal parent must be realized.");
        window = LinuxNative.g_object_ref(native); widget = LinuxNative.g_object_ref(parent.Handle);
        root = GCHandle.ToIntPtr(GCHandle.Alloc(this));
        if (LinuxPortalParentNative.gdk_wayland_window_export_handle(window, (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, void>)&Exported, root,
            (nint)(delegate* unmanaged[Cdecl]<nint, void>)&Released) == 0)
        { GCHandle.FromIntPtr(root).Free(); root = 0; throw new NotSupportedException("The compositor cannot export this Wayland parent window."); }
        destroyed = LinuxNative.g_signal_connect_data(widget, "destroy", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&ParentDestroyed, root, 0, 0);
        cancellation = token.Register(() => { try { dispatcher.PostSystem(DisposeOnUi); } catch (InvalidOperationException error) { completion.TrySetException(error); } });
    }
    private void DisposeOnUi()
    {
        if (disposed) return; disposed = true;
        completion.TrySetCanceled(); cancellation.Dispose();
        if (destroyed != 0) LinuxNative.g_signal_handler_disconnect(widget, destroyed);
        if (root != 0) LinuxPortalParentNative.gdk_wayland_window_unexport_handle(window);
        if (window != 0) { LinuxNative.g_object_unref(window); window = 0; }
        if (widget != 0) { LinuxNative.g_object_unref(widget); widget = 0; }
    }
    public async ValueTask DisposeAsync() => await dispatcher.InvokeSystemAsync(() => { DisposeOnUi(); return true; }).ConfigureAwait(false);
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Exported(nint window, nint handle, nint data)
    { using var scope = UiExecutionContext.Suppress(); var parent = (LinuxPortalParent)GCHandle.FromIntPtr(data).Target!; if (!parent.disposed) parent.completion.TrySetResult("wayland:" + LinuxNative.Utf8(handle)); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ParentDestroyed(nint widget, nint data)
    { using var scope = UiExecutionContext.Suppress(); var parent = (LinuxPortalParent)GCHandle.FromIntPtr(data).Target!; parent.DisposeOnUi(); }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Released(nint data)
    { using var scope = UiExecutionContext.Suppress(); var root = GCHandle.FromIntPtr(data); ((LinuxPortalParent)root.Target!).root = 0; root.Free(); }
}
internal static partial class LinuxPortalParentNative
{
    [LibraryImport("libgdk-3.so.0")] internal static partial int gdk_wayland_window_export_handle(nint window, nint callback, nint data, nint destroy);
    [LibraryImport("libgdk-3.so.0")] internal static partial void gdk_wayland_window_unexport_handle(nint window);
}
