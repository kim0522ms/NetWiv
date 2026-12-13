using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow
{
    // A local socket pair supplies WebKit with a pollable GInputStream. Only the
    // bounded kernel queue sits between the async producer and WebKit's reader.
    private unsafe void StartStream(PendingResource pending, ResourceResponse response)
    {
        int* pair = stackalloc int[2];
        if (SocketPair(1, 1 | 0x80000, 0, pair) != 0) // AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC
            throw new IOException("Could not allocate a resource stream.");
        var reader = UnixInputStreamNew(pair[0], 1);
        var writer = new SafeSocketHandle(pair[1], ownsHandle: true);
        try
        {
            var root = GCHandle.Alloc(pending.Cancellation);
            WeakRef(reader, (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&ReaderReleased, GCHandle.ToIntPtr(root));
            _streaming.TryAdd(pending, 0);
            FinishWithStream(pending.Request, response, reader, response.BodyLength, response.BodyLength);
            _ = Task.Run(() => PumpStreamAsync(writer, pending, response));
        }
        catch
        {
            _streaming.TryRemove(pending, out _);
            writer.Dispose();
            throw;
        }
    }

    private async Task PumpStreamAsync(SafeSocketHandle writer, PendingResource pending, ResourceResponse response)
    {
        try
        {
            using var socket = new Socket(writer);
            using var destination = new NetworkStream(socket);
            await response.CopyStreamAsync(destination.WriteAsync, pending.Cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception) { /* Closing the socket signals a truncated response to WebKit. */ }
        finally
        {
            writer.Dispose();
            _streaming.TryRemove(pending, out _);
            pending.Cancellation.Dispose();
            await response.BodyStream!.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static void CancelReader(CancellationTokenSource cancellation)
    {
        try { _ = cancellation.CancelAsync(); }
        catch (ObjectDisposedException) { /* Producer already drained. */ }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ReaderReleased(nint data, nint reader)
    {
        var root = GCHandle.FromIntPtr(data);
        try { CancelReader((CancellationTokenSource)root.Target!); }
        finally { root.Free(); }
    }

    [LibraryImport("libc", EntryPoint = "socketpair")]
    private static unsafe partial int SocketPair(int domain, int type, int protocol, int* pair);
    [LibraryImport("libgio-2.0.so.0", EntryPoint = "g_unix_input_stream_new")]
    private static partial nint UnixInputStreamNew(int descriptor, int close);
    [LibraryImport("libgobject-2.0.so.0", EntryPoint = "g_object_weak_ref")]
    private static partial void WeakRef(nint instance, nint callback, nint data);
}
