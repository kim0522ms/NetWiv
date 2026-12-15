using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NetWiv.Security.Vault;

/// <summary>A single-writer, password-encrypted vault. Disposal discards uncommitted changes.</summary>
public sealed partial class SecretVault : IDisposable, IAsyncDisposable
{
    private const int MaximumEntries = 128;
    private const int MaximumCredentialLength = 64 * 1024;
    private static readonly SemaphoreSlim Workers = new(2);
    private readonly object _gate = new();
    private readonly Guid _session = Guid.NewGuid();
    private readonly Dictionary<Guid, Entry> _entries = new();
    private readonly string _path;
    private readonly FileStream _fileLock;
    private readonly SecureBuffer _key;
    private readonly byte[] _header;
    private volatile bool _closing;
    internal bool IsClosing => _closing;
    private bool _borrowing;
    private bool _released;

    private sealed record Entry(byte Kind, SecureBuffer Value);

    private SecretVault(string path, FileStream fileLock, SecureBuffer key, byte[] header)
    { _path = path; _fileLock = fileLock; _key = key; _header = header; }

    /// <summary>Copies password bytes immediately to guarded memory. The caller owns erasure of its input.</summary>
    public static Task<SecretVault> CreateAsync(string path, ReadOnlySpan<byte> password, CancellationToken cancellationToken = default) =>
        Start(path, password, create: true, cancellationToken);

    /// <summary>Authenticates the entire snapshot before publishing any secret handles.</summary>
    public static Task<SecretVault> OpenAsync(string path, ReadOnlySpan<byte> password, CancellationToken cancellationToken = default) =>
        Start(path, password, create: false, cancellationToken);

    private static Task<SecretVault> Start(string path, ReadOnlySpan<byte> password, bool create, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (password.Length is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(password), "Password must contain 1..1024 bytes.");
        var fullPath = Path.GetFullPath(path);
        var input = SecureBuffer.Copy(password);
        return OpenCoreAsync(fullPath, input, create, cancellationToken);
    }

    private static async Task<SecretVault> OpenCoreAsync(string path, SecureBuffer password, bool create, CancellationToken cancellationToken)
    {
        using (password)
            return await RunWorker(() =>
            {
                var lockOptions = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) lockOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var fileLock = new FileStream(path + ".lock", lockOptions);
                SecretVault? vault = null;
                SecureBuffer? key = null;
                try
                {
                    if (create && File.Exists(path)) throw new IOException("A vault already exists at the destination.");
                    var bytes = create ? null : Snapshot.Read(path);
                    var header = create ? Snapshot.NewHeader() : bytes![..Snapshot.HeaderLength];
                    key = Snapshot.Derive(password, header);
                    cancellationToken.ThrowIfCancellationRequested();
                    vault = new SecretVault(path, fileLock, key, header);
                    if (bytes is not null)
                    {
                        using var payload = Snapshot.Decrypt(bytes, key);
                        vault.Load(payload.Span);
                    }
                    else vault.Commit(cancellationToken);
                    return vault;
                }
                catch
                {
                    if (vault is not null) vault.Dispose();
                    else { key?.Dispose(); fileLock.Dispose(); }
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> RunWorker<T>(Func<T> work, CancellationToken cancellationToken)
    {
        await Workers.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(work, cancellationToken).ConfigureAwait(false); }
        finally { Workers.Release(); }
    }

    public CredentialHandle StoreCredential(ReadOnlySpan<byte> secret)
    {
        if (secret.Length is < 1 or > MaximumCredentialLength) throw new ArgumentOutOfRangeException(nameof(secret));
        lock (_gate)
        {
            EnsureReady();
            EnsureCapacity(secret.Length);
            var id = Guid.NewGuid();
            _entries.Add(id, new Entry(1, SecureBuffer.Copy(secret)));
            return new CredentialHandle(_session, id);
        }
    }

    /// <summary>Runs a synchronous callback under the vault lease. Do not retain the span or block on vault operations.</summary>
    public void UseCredential(CredentialHandle handle, SecretReader reader)
        => UseBorrowed(handle, 1, reader);

    private void UseBorrowed(SecretHandle handle, byte kind, SecretReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (_gate)
        {
            var entry = Resolve(handle, kind);
            _borrowing = true;
            try { reader(entry.Value.Span); }
            finally { _borrowing = false; if (_closing) Release(); }
        }
    }

    private Task<T> Schedule<T>(Func<T> work, CancellationToken cancellationToken)
    {
        lock (_gate) EnsureReady();
        return RunWorker(work, cancellationToken);
    }

    public Task<SigningKeyHandle> GenerateSigningKeyAsync(CancellationToken cancellationToken = default) => Schedule(() =>
    {
        lock (_gate)
        {
            EnsureReady();
            EnsureCapacity(32);
            var seed = new SecureBuffer(32);
            var id = Guid.NewGuid();
            unsafe { Sodium.randombytes_buf(seed.Pointer, 32); }
            _entries.Add(id, new Entry(2, seed));
            return new SigningKeyHandle(_session, id);
        }
    }, cancellationToken);

    public IReadOnlyList<Guid> GetCredentialIds() { lock (_gate) { EnsureReady(); return _entries.Where(x => x.Value.Kind == 1).Select(x => x.Key).ToArray(); } }
    public IReadOnlyList<Guid> GetSigningKeyIds() { lock (_gate) { EnsureReady(); return _entries.Where(x => x.Value.Kind == 2).Select(x => x.Key).ToArray(); } }
    public CredentialHandle GetCredential(Guid id) { lock (_gate) { var handle = new CredentialHandle(_session, id); Resolve(handle, 1); return handle; } }
    public SigningKeyHandle GetSigningKey(Guid id) { lock (_gate) { var handle = new SigningKeyHandle(_session, id); Resolve(handle, 2); return handle; } }

    public Task<byte[]> GetPublicKeyAsync(SigningKeyHandle handle, CancellationToken cancellationToken = default) =>
        Schedule(() => SigningOperation(handle, null), cancellationToken);

    public Task<byte[]> SignAsync(SigningKeyHandle handle, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) =>
        Schedule(() => SigningOperation(handle, message), cancellationToken);

    private unsafe byte[] SigningOperation(SigningKeyHandle handle, ReadOnlyMemory<byte>? message)
    {
        lock (_gate)
        {
            var entry = Resolve(handle, 2);
            using var expanded = new SecureBuffer(64);
            var publicKey = new byte[32];
            fixed (byte* pointer = publicKey)
                Sodium.Check(Sodium.crypto_sign_seed_keypair(pointer, expanded.Pointer, entry.Value.Pointer));
            if (message is null) return publicKey;
            var signature = new byte[64];
            fixed (byte* output = signature)
            fixed (byte* input = message.Value.Span)
                Sodium.Check(Sodium.crypto_sign_detached(output, null, input, (ulong)message.Value.Length, expanded.Pointer));
            return signature;
        }
    }

    public void Delete(SecretHandle handle)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(handle);
            byte kind = handle switch { CredentialHandle => 1, SigningKeyHandle => 2, MnemonicHandle => 3,
                SeedHandle => 4, DerivationKeyHandle => 5, X25519KeyHandle => 6, _ => throw new ArgumentException("Unknown secret handle.", nameof(handle)) };
            var entry = Resolve(handle, kind);
            _entries.Remove(handle.Id);
            entry.Value.Dispose();
        }
    }

    public Task CommitAsync(CancellationToken cancellationToken = default) => Schedule(() =>
    {
        lock (_gate) { EnsureReady(); Commit(cancellationToken); }
        return true;
    }, cancellationToken);

    private void Commit(CancellationToken cancellationToken)
    {
        using var payload = new SecureBuffer(4 + _entries.Sum(x => 21 + x.Value.Value.Length));
        BinaryPrimitives.WriteInt32LittleEndian(payload.Span, _entries.Count);
        var offset = 4;
        foreach (var (id, entry) in _entries)
        {
            id.TryWriteBytes(payload.Span[offset..]); offset += 16;
            payload.Span[offset++] = entry.Kind;
            BinaryPrimitives.WriteInt32LittleEndian(payload.Span[offset..], entry.Value.Length); offset += 4;
            entry.Value.Span.CopyTo(payload.Span[offset..]); offset += entry.Value.Length;
        }
        AtomicFile.Write(_path, Snapshot.Encrypt(payload, _key, _header), cancellationToken);
    }

    private void Load(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4) throw new InvalidDataException("Invalid vault entries.");
        var count = BinaryPrimitives.ReadInt32LittleEndian(payload);
        if (count is < 0 or > MaximumEntries) throw new InvalidDataException("Invalid vault entry count.");
        var offset = 4;
        for (var index = 0; index < count; index++)
        {
            if (payload.Length - offset < 21) throw new InvalidDataException("Truncated vault entry.");
            var id = new Guid(payload.Slice(offset, 16)); offset += 16;
            var kind = payload[offset++];
            var length = BinaryPrimitives.ReadInt32LittleEndian(payload[offset..]); offset += 4;
            if (id == Guid.Empty || _entries.ContainsKey(id) || length < 1 || length > MaximumCredentialLength || length > payload.Length - offset ||
                !ValidLength(kind, length))
                throw new InvalidDataException("Invalid vault entry.");
            if (kind == 3)
            {
                try { KeyDerivation.ValidateMnemonic(payload.Slice(offset, length)); }
                catch (ArgumentException error) { throw new InvalidDataException("Invalid stored BIP39 mnemonic.", error); }
            }
            _entries.Add(id, new Entry(kind, SecureBuffer.Copy(payload.Slice(offset, length))));
            offset += length;
        }
        if (offset != payload.Length) throw new InvalidDataException("Unexpected vault payload trailing data.");
    }

    private static bool ValidLength(byte kind, int length) => kind switch
    { 1 => true, 2 or 6 => length == 32, 3 => length <= 215, 4 => length is >= 16 and <= 64, 5 => length == 64, _ => false };

    private void EnsureCapacity(int size)
    {
        if (_entries.Count >= MaximumEntries || 4 + _entries.Sum(x => 21 + x.Value.Value.Length) + 21 + size > Snapshot.MaximumPayload)
            throw new InvalidOperationException("Vault capacity exceeded.");
    }

    private Entry Resolve(SecretHandle handle, byte kind)
    {
        ArgumentNullException.ThrowIfNull(handle);
        EnsureReady();
        if (handle.Session != _session || !_entries.TryGetValue(handle.Id, out var entry) || entry.Kind != kind)
            throw new ArgumentException("The secret handle is stale, has the wrong type, or belongs to another vault session.", nameof(handle));
        return entry;
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(_closing, this);
        if (_borrowing) throw new InvalidOperationException("Vault operations cannot be reentered from a borrowed secret callback.");
    }

    public void Dispose()
    {
        _closing = true;
        lock (_gate)
        {
            if (!_borrowing) Release();
        }
    }

    private void Release()
    {
        if (_released) return;
        _released = true;
        foreach (var entry in _entries.Values) entry.Value.Dispose();
        _entries.Clear();
        _key.Dispose();
        _fileLock.Dispose();
    }

    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
}
