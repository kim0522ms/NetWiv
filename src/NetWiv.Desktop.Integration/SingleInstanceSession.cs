using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using NetWiv.Desktop;

namespace NetWiv.Desktop.Integration;

public sealed record LaunchActivation(IReadOnlyList<string> Arguments, string WorkingDirectory);
public sealed record InstanceAdmission(SingleInstanceSession? Primary, bool Forwarded);

/// <summary>Per-user application instance, bounded authenticated pipe transport and owned lifetime.</summary>
public sealed partial class SingleInstanceSession : IAsyncDisposable, IDesktopLifecycle
{
    internal const int MaximumFrame = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly FileStream[] _presence;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<LaunchActivation> _activations = Channel.CreateBounded<LaunchActivation>(new BoundedChannelOptions(32)
    { FullMode = BoundedChannelFullMode.Wait });
    private readonly string _pipeName;
    private readonly Task _listener;
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    private SingleInstanceSession(FileStream[] presence, string[] names, NamedPipeServerStream[] servers)
    {
        _presence = presence;
        _pipeName = names[0];
        _listener = Task.WhenAll(Listen(names[0], servers[0]), Listen(names[1], servers[1]));
    }

    public static async Task<InstanceAdmission> StartOrForwardAsync(DesktopAppIdentity identity, LaunchActivation activation,
        string? stateDirectory = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var payload = Encode(activation);
        var user = CurrentUserScope();
        string[] brands = [PersistentIdentity.Original, PersistentIdentity.Neutral];
        var keys = brands.Select(brand => PipeIdentity(identity.Identifier, user, brand)).ToArray();
        var names = keys.Select(key => key.Name).ToArray();
        var locks = new string[2];
        for (int i = 0; i < keys.Length; i++)
        {
            if (!OperatingSystem.IsWindows()) ValidateUnixPipePath(names[i], Path.GetTempPath());
            var root = stateDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), brands[i], "instances");
            if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("Instance state directory must be absolute.", nameof(stateDirectory));
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                if (!Directory.Exists(root)) Directory.CreateDirectory(root, privateMode);
                if ((File.GetUnixFileMode(root) & ~privateMode) != 0) throw new UnauthorizedAccessException("Instance state directory must be private to the current user.");
            }
            else Directory.CreateDirectory(root);
            locks[i] = Path.Combine(root, keys[i].Hash + ".lock");
        }
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        // Acquire in a fixed order, then listen on both pre-transition pipe names.
        // A busy second lock must release the first before forwarding to the old primary.
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            var handles = new FileStream[2];
            var servers = new NamedPipeServerStream[2];
            int index = 0;
            try
            {
                for (; index < locks.Length; index++)
                    handles[index] = new FileStream(locks[index], options);
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i < names.Length; i++) servers[i] = NewServer(names[i]);
                return new(new SingleInstanceSession(handles, names, servers), false);
            }
            catch (Exception error)
            {
                foreach (var server in servers) server?.Dispose();
                foreach (var file in handles) file?.Dispose();
                if (error is not IOException) throw;
                if (index == locks.Length)
                {
                    // Windows can close the pipes of an exited primary after its file locks. Wait for that instead of
                    // failing the launch; a pipe that stays busy is still reported as such.
                    const int pipeBusy = 231;
                    if (!OperatingSystem.IsWindows() || (error.HResult & 0xffff) != pipeBusy) throw;
                    try { await Task.Delay(20, timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { ExceptionDispatchInfo.Throw(error); }
                    continue;
                }
            }

            using var client = new NamedPipeClientStream(".", names[index], PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            // Retry only before connecting, never replay a sent activation.
            try { await client.ConnectAsync(100, timeout.Token).ConfigureAwait(false); }
            catch (TimeoutException) { continue; }
            await client.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
            var acknowledgement = new byte[1];
            await client.ReadExactlyAsync(acknowledgement, timeout.Token).ConfigureAwait(false);
            if (acknowledgement[0] != 1) throw new IOException("The primary instance could not admit this activation.");
            return new(null, true);
        }
    }

    private static NamedPipeServerStream NewServer(string name) => new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    internal static (string Name, string Hash) PipeIdentity(string identifier, string user)
        => PipeIdentity(identifier, user, PersistentIdentity.Original);

    private static (string Name, string Hash) PipeIdentity(string identifier, string user, string brand)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(brand + ".SingleInstance.v1\0" + identifier + "\0" + user));
        var compact = Convert.ToBase64String(digest.AsSpan(0, 16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return ("nw1-" + compact, Convert.ToHexString(digest));
    }

    internal static void ValidateUnixPipePath(string name, string temporaryDirectory)
    {
        // .NET 8+ relative pipe names use this prefix under the process OS temporary directory.
        // The endpoint applies the runtime's native byte limit, including its terminating NUL.
        try { _ = new UnixDomainSocketEndPoint(Path.Combine(temporaryDirectory, "CoreFxPipe_" + name)); }
        catch (ArgumentOutOfRangeException)
        {
            throw new PathTooLongException("The OS temporary directory leaves insufficient space for the activation socket. " +
                "A shorter private OS temporary directory must be configured before process startup.");
        }
    }

    private static string CurrentUserScope()
    {
        if (!OperatingSystem.IsWindows()) return EffectiveUserId().ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new UnauthorizedAccessException("The current user identity is unavailable.");
    }

    internal string PipeName => _pipeName;

    public IAsyncEnumerable<LaunchActivation> Activations(CancellationToken cancellationToken = default) => _activations.Reader.ReadAllAsync(cancellationToken);

    private async Task Listen(string name, NamedPipeServerStream first)
    {
        var server = first;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    var prefix = new byte[4];
                    await server.ReadExactlyAsync(prefix, timeout.Token).ConfigureAwait(false);
                    var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
                    if (length is < 8 or > MaximumFrame) throw new InvalidDataException("Invalid activation frame length.");
                    var payload = new byte[length];
                    await server.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
                    var activation = Decode(payload);
                    var accepted = _activations.Writer.TryWrite(activation);
                    await server.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)2 }, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or OperationCanceledException or DecoderFallbackException or ArgumentException) { }
                if (_stop.IsCancellationRequested) break;
                // Unix clients may already be queued on the listening socket when the ACK is read.
                // Keep that socket alive across requests; disposing it resets the queued clients.
                if (!OperatingSystem.IsWindows())
                {
                    if (server.IsConnected) server.Disconnect();
                    continue;
                }
                server.Dispose();
                server = NewServer(name);
            }
        }
        finally { server.Dispose(); }
    }

    internal static byte[] Encode(LaunchActivation activation)
    {
        if (activation.Arguments.Count > 128 || !Path.IsPathFullyQualified(activation.WorkingDirectory)) throw new ArgumentException("Invalid launch activation.");
        DesktopAppIdentity.ValidateText(activation.WorkingDirectory, nameof(activation), 4096);
        using var body = new MemoryStream();
        using (var writer = new BinaryWriter(body, Utf8, leaveOpen: true))
        {
            WriteText(writer, activation.WorkingDirectory);
            writer.Write(activation.Arguments.Count);
            foreach (var argument in activation.Arguments)
            { DesktopAppIdentity.ValidateText(argument, nameof(activation), 8192, true); WriteText(writer, argument); }
        }
        if (body.Length > MaximumFrame) throw new ArgumentException("Activation exceeds the bounded frame size.");
        var result = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(result, (int)body.Length);
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(result.AsSpan(4));
        return result;
    }

    private static void WriteText(BinaryWriter writer, string text)
    { var bytes = Utf8.GetBytes(text); writer.Write(bytes.Length); writer.Write(bytes); }

    internal static LaunchActivation Decode(byte[] payload)
    {
        if (payload.Length is < 8 or > MaximumFrame) throw new InvalidDataException("Activation exceeds the bounded frame size.");
        var offset = 0;
        string ReadText(int maximum, bool allowEmpty = false)
        {
            if (payload.Length - offset < 4) throw new InvalidDataException("Truncated activation.");
            var length = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(offset)); offset += 4;
            if (length < 0 || length > payload.Length - offset || length > maximum * 4) throw new InvalidDataException("Invalid activation string.");
            var text = Utf8.GetString(payload, offset, length); offset += length;
            if ((!allowEmpty && string.IsNullOrWhiteSpace(text)) || text.Length > maximum || text.Any(char.IsControl))
                throw new InvalidDataException("Invalid activation string.");
            return text;
        }
        var cwd = ReadText(4096);
        if (!Path.IsPathFullyQualified(cwd) || payload.Length - offset < 4) throw new InvalidDataException("Invalid activation directory.");
        var count = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(offset)); offset += 4;
        if (count is < 0 or > 128) throw new InvalidDataException("Invalid activation argument count.");
        var arguments = new string[count];
        for (var index = 0; index < count; index++) arguments[index] = ReadText(8192, true);
        if (offset != payload.Length) throw new InvalidDataException("Trailing activation payload.");
        return new(Array.AsReadOnly(arguments), cwd);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate) return new ValueTask(_disposeTask ??= DisposeCore());
    }

    ValueTask IDesktopLifecycle.StartAsync(DesktopSession session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_disposeGate) ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
        return ValueTask.CompletedTask;
    }

    ValueTask IDesktopLifecycle.StopAsync(DesktopSession session, CancellationToken cancellationToken) => DisposeAsync();

    private async Task DisposeCore()
    {
        _stop.Cancel();
        try { await _listener.ConfigureAwait(false); }
        finally
        {
            _activations.Writer.TryComplete();
            foreach (var handle in _presence) handle.Dispose();
            _stop.Dispose();
        }
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial uint EffectiveUserId();
}
