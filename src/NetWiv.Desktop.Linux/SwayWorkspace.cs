using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace NetWiv.Desktop.Linux;

public sealed partial class LinuxDesktopBackend
{
    /// <summary>Moves the sole mapped, owned native Wayland window to a positive Sway workspace number.
    /// Requires a matching SWAYSOCK. Cancellation is honored up to command submission.</summary>
    public async ValueTask MoveToSwayWorkspaceAsync(IWindowHost window, int number, CancellationToken beforeAdmission = default)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        beforeAdmission.ThrowIfCancellationRequested();
        if (!_running) throw new InvalidOperationException("A running GTK backend is required.");
        var path = Environment.GetEnvironmentVariable("SWAYSOCK");
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
            throw new NotSupportedException("Sway workspace placement requires SWAYSOCK.");

        (int Compositor, string Title) CheckWindow()
        {
            if (window is not LinuxWindow host || !_windows.Contains(host))
                throw new ArgumentException("A live GTK window from this backend is required.", nameof(window));
            if (_windows.Count != 1 || InteractionNative.gtk_widget_get_mapped(host.Handle) == 0)
                throw new InvalidOperationException("Sway placement requires one live, mapped window.");
            return SwayWorkspace.Identify(host.Handle);
        }

        var owner = await Dispatcher.InvokeAsync(CheckWindow, beforeAdmission).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, beforeAdmission);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), admission.Token).ConfigureAwait(false);
            if (SwayWorkspace.PeerProcess(checked((int)socket.Handle)) != owner.Compositor)
                throw new NotSupportedException("SWAYSOCK and the GTK display belong to different compositors.");
            using var stream = new NetworkStream(socket);
            await SwayWorkspace.RequireSwayAsync(stream, admission.Token).ConfigureAwait(false);
            var target = await SwayWorkspace.FindAsync(stream, owner.Title, admission.Token).ConfigureAwait(false);
            if (await Dispatcher.InvokeAsync(CheckWindow, admission.Token).ConfigureAwait(false) != owner)
                throw new InvalidOperationException("The GTK window changed during Sway placement.");
            admission.Token.ThrowIfCancellationRequested();
            if (target.Workspace == number) return;
            await SwayWorkspace.MoveAsync(stream, target.Id, number, timeout.Token).ConfigureAwait(false);
            var result = await SwayWorkspace.FindAsync(stream, owner.Title, timeout.Token).ConfigureAwait(false);
            if (result.Id != target.Id || result.Workspace != number ||
                await Dispatcher.InvokeAsync(CheckWindow, timeout.Token).ConfigureAwait(false) != owner)
                throw new InvalidOperationException("Sway did not place the selected window on the requested workspace.");
        }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("Sway workspace placement could not be confirmed.", error);
        }
    }
}

internal static partial class SwayWorkspace
{
    internal static (int Compositor, string Title) Identify(nint window)
    {
        var display = FeatureNative.gdk_display_get_default();
        if (Native.Utf8(FeatureNative.g_type_name_from_instance(display)) != "GdkWaylandDisplay")
            throw new NotSupportedException("Sway workspace placement requires native Wayland.");
        // GTK dialogs and other native toplevels need not be registered with the backend.
        var windows = gtk_window_list_toplevels();
        try
        {
            for (var link = windows; link != 0; link = Marshal.ReadIntPtr(link, IntPtr.Size))
            {
                var other = Marshal.ReadIntPtr(link);
                if (other != window && InteractionNative.gtk_widget_get_mapped(other) != 0)
                    throw new InvalidOperationException("Another GTK toplevel is mapped.");
            }
        }
        finally { g_list_free(windows); }
        var wayland = gdk_wayland_display_get_wl_display(display);
        if (wayland == 0) throw new NotSupportedException("GTK has no active Wayland connection.");
        return (PeerProcess(wl_display_get_fd(wayland)), Native.Utf8(gtk_window_get_title(window)));
    }

    internal static int PeerProcess(int descriptor)
    {
        const int SolSocket = 1, SoPeerCred = 17;
        uint length = 12; // struct ucred on Linux: pid, uid, gid
        if (getsockopt(descriptor, SolSocket, SoPeerCred, out var peer, ref length) != 0 || length != 12 || peer.Pid <= 0)
            throw new NotSupportedException("The compositor process could not be identified.");
        return peer.Pid;
    }

    internal static async Task RequireSwayAsync(Stream stream, CancellationToken token)
    {
        using var version = await RequestAsync(stream, 7, "", token).ConfigureAwait(false); // GET_VERSION
        if (!version.RootElement.TryGetProperty("variant", out var variant) || !variant.ValueEquals("sway"))
            throw new NotSupportedException("The Wayland compositor is not Sway.");
    }

    internal static async Task<(long Id, int Workspace)> FindAsync(Stream stream, string title, CancellationToken token)
    {
        using var tree = await RequestAsync(stream, 4, "", token).ConfigureAwait(false); // GET_TREE
        long id = 0;
        int workspace = -1;
        Visit(tree.RootElement, null);
        if (id == 0) throw new InvalidOperationException("The mapped GTK window was not found in Sway.");
        return (id, workspace);

        void Visit(JsonElement node, int? number)
        {
            if (node.GetProperty("type").ValueEquals("workspace"))
                number = node.TryGetProperty("num", out var num) ? num.GetInt32() : null;
            if (node.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.GetInt32() == Environment.ProcessId)
            {
                if (id != 0 || number is null || !node.GetProperty("shell").ValueEquals("xdg_shell") ||
                    !node.GetProperty("name").ValueEquals(title) || !node.GetProperty("id").TryGetInt64(out id) || id <= 0)
                    throw new InvalidOperationException("Sway cannot uniquely identify the requested native window.");
                workspace = number.Value;
            }
            foreach (var child in node.GetProperty("nodes").EnumerateArray()) Visit(child, number);
            foreach (var child in node.GetProperty("floating_nodes").EnumerateArray()) Visit(child, number);
        }
    }

    internal static async Task MoveAsync(Stream stream, long id, int number, CancellationToken token)
    {
        // Never fall back to the focused window. Only numeric fields are interpolated.
        var command = FormattableString.Invariant($"[con_id={id} pid={Environment.ProcessId}] move container to workspace number {number}");
        using var reply = await RequestAsync(stream, 0, command, token).ConfigureAwait(false); // RUN_COMMAND
        if (reply.RootElement.GetArrayLength() != 1 || !reply.RootElement[0].GetProperty("success").GetBoolean())
            throw new InvalidOperationException("Sway rejected the workspace move.");
    }

    private static async Task<JsonDocument> RequestAsync(Stream stream, int type, string command, CancellationToken token)
    {
        const int HeaderSize = 14;
        var packet = new byte[HeaderSize + command.Length];
        "i3-ipc"u8.CopyTo(packet);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(6), command.Length);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(10), type);
        Encoding.ASCII.GetBytes(command, packet.AsSpan(HeaderSize));
        await stream.WriteAsync(packet, token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(packet.AsMemory(0, HeaderSize), token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(6));
        if (!packet.AsSpan(0, 6).SequenceEqual("i3-ipc"u8) || BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(10)) != type ||
            length is <= 0 or > 8 * 1024 * 1024)
            throw new InvalidDataException("Invalid Sway IPC response header.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
        return JsonDocument.Parse(body);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Peer { public int Pid; public uint Uid, Gid; }
    [LibraryImport("libc")] private static partial int getsockopt(int socket, int level, int name, out Peer credentials, ref uint length);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_list_toplevels();
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_list_free(nint list);
    [LibraryImport("libgtk-3.so.0")] private static partial nint gtk_window_get_title(nint window);
    [LibraryImport("libgdk-3.so.0")] private static partial nint gdk_wayland_display_get_wl_display(nint display);
    [LibraryImport("libwayland-client.so.0")] private static partial int wl_display_get_fd(nint display);
}
