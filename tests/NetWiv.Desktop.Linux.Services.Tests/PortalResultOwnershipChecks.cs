using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NetWiv.Desktop;
using NetWiv.Desktop.Services;

internal static partial class PortalResultOwnershipChecks
{
    internal static void Verify(Action<bool, string> check)
    {
        // A Response may arrive before the method reply: abort must release its already-owned result.
        var beforeReply = new LinuxPortalShortcuts.PendingRequest();
        var first = new Storage(); beforeReply.Complete(first.Create()); beforeReply.AbandonResult();
        check(first.Released == 1, "actual GLib result released when method reply is abandoned after Response");
        // The native signal may instead arrive after cancellation/removal began.
        var afterCancel = new LinuxPortalShortcuts.PendingRequest();
        var second = new Storage(); afterCancel.AbandonResult(); afterCancel.Complete(second.Create());
        check(second.Released == 1, "late GLib result released after request abandonment");
        var transferred = new LinuxPortalShortcuts.PendingRequest();
        var third = new Storage(); transferred.Complete(third.Create());
        var taken = transferred.TakeResult(); transferred.AbandonResult();
        check(third.Released == 0, "GLib result take transfers ownership out of pending request");
        g_variant_unref(taken);
        check(third.Released == 1, "transferred GLib result final native reference released exactly once");
    }
    private sealed class Storage
    {
        internal int Released;
        private nint bytes;
        internal unsafe nint Create()
        {
            bytes = Marshal.AllocHGlobal(4); Marshal.WriteInt32(bytes, 42);
            var root = GCHandle.ToIntPtr(GCHandle.Alloc(this));
            var type = g_variant_type_new("u");
            try { return g_variant_ref_sink(g_variant_new_from_data(type, bytes, 4, 1, (nint)(delegate* unmanaged[Cdecl]<nint, void>)&Release, root)); }
            finally { g_variant_type_free(type); }
        }
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void Release(nint data)
        {
            using var scope = UiExecutionContext.Suppress();
            var root = GCHandle.FromIntPtr(data); var storage = (Storage)root.Target!;
            Marshal.FreeHGlobal(storage.bytes); Interlocked.Increment(ref storage.Released); root.Free();
        }
    }
    [LibraryImport("libglib-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial nint g_variant_type_new(string type);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_variant_type_free(nint type);
    [LibraryImport("libglib-2.0.so.0")] private static partial nint g_variant_new_from_data(nint type, nint data, nuint size, int trusted, nint notify, nint userData);
    [LibraryImport("libglib-2.0.so.0")] private static partial nint g_variant_ref_sink(nint value);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_variant_unref(nint value);
}
