namespace NetWiv.Security.Vault;

public sealed partial class SecretVault
{
    public IReadOnlyList<SecretDescription> ListSecrets()
    {
        lock (_gate) { EnsureReady(); return _entries.Select(item => new SecretDescription(item.Key, (VaultSecretKind)item.Value.Kind)).ToArray(); }
    }

    public MnemonicHandle GetMnemonic(Guid id) { lock (_gate) { var handle = new MnemonicHandle(_session, id); Resolve(handle, 3); return handle; } }
    public SeedHandle GetSeed(Guid id) { lock (_gate) { var handle = new SeedHandle(_session, id); Resolve(handle, 4); return handle; } }
    public DerivationKeyHandle GetDerivationKey(Guid id) { lock (_gate) { var handle = new DerivationKeyHandle(_session, id); Resolve(handle, 5); return handle; } }
    public X25519KeyHandle GetX25519Key(Guid id) { lock (_gate) { var handle = new X25519KeyHandle(_session, id); Resolve(handle, 6); return handle; } }

    /// <summary>Copies a validated canonical English BIP39 phrase without creating a managed phrase string.</summary>
    public MnemonicHandle ImportMnemonic(ReadOnlySpan<byte> canonicalEnglishMnemonic)
    {
        lock (_gate)
        {
            EnsureReady(); KeyDerivation.ValidateMnemonic(canonicalEnglishMnemonic);
            return new(_session, StoreOwned(3, SecureBuffer.Copy(canonicalEnglishMnemonic)));
        }
    }

    public void UseMnemonic(MnemonicHandle handle, SecretReader reader) => UseBorrowed(handle, 3, reader);

    public Task<MnemonicHandle> GenerateMnemonicAsync(int entropyBits = 256, CancellationToken cancellationToken = default)
    {
        if (entropyBits is not (128 or 160 or 192 or 224 or 256)) throw new ArgumentOutOfRangeException(nameof(entropyBits));
        return Schedule(() =>
        {
            lock (_gate)
            {
                EnsureReady(); EnsureCapacity(215);
                using var entropy = new SecureBuffer(entropyBits / 8);
                unsafe { Sodium.randombytes_buf(entropy.Pointer, (nuint)entropy.Length); }
                return new MnemonicHandle(_session, StoreOwned(3, KeyDerivation.Mnemonic(entropy.Span)));
            }
        }, cancellationToken);
    }

    /// <summary>Passphrase must already be NFKD-normalized UTF-8; this API deliberately does not materialize immutable strings.</summary>
    public Task<SeedHandle> RecoverSeedAsync(MnemonicHandle mnemonic, ReadOnlySpan<byte> nfkdPassphraseUtf8 = default,
        CancellationToken cancellationToken = default)
    {
        if (nfkdPassphraseUtf8.Length > 1024) throw new ArgumentOutOfRangeException(nameof(nfkdPassphraseUtf8));
        return RecoverSeedCore(mnemonic, SecureBuffer.Copy(nfkdPassphraseUtf8), cancellationToken);
    }

    private async Task<SeedHandle> RecoverSeedCore(MnemonicHandle mnemonic, SecureBuffer passphrase, CancellationToken cancellationToken)
    {
        using (passphrase)
            return await Schedule(() =>
            {
                lock (_gate)
                {
                    var phrase = Resolve(mnemonic, 3); EnsureCapacity(64);
                    return new SeedHandle(_session, StoreOwned(4, KeyDerivation.Bip39Seed(phrase.Value.Span, passphrase.Span)));
                }
            }, cancellationToken).ConfigureAwait(false);
    }

    public SeedHandle ImportSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length is < 16 or > 64) throw new ArgumentOutOfRangeException(nameof(seed));
        lock (_gate) { EnsureReady(); return new(_session, StoreOwned(4, SecureBuffer.Copy(seed))); }
    }

    public Task<SeedHandle> GenerateSeedAsync(int sizeBytes = 64, CancellationToken cancellationToken = default)
    {
        if (sizeBytes is < 16 or > 64) throw new ArgumentOutOfRangeException(nameof(sizeBytes));
        return Schedule(() =>
        {
            lock (_gate)
            {
                EnsureReady(); EnsureCapacity(sizeBytes);
                var seed = new SecureBuffer(sizeBytes);
                unsafe { Sodium.randombytes_buf(seed.Pointer, (nuint)sizeBytes); }
                return new SeedHandle(_session, StoreOwned(4, seed));
            }
        }, cancellationToken);
    }

    public Task<DerivationKeyHandle> DeriveKeyAsync(SeedHandle seed, IReadOnlyList<uint> hardenedPath,
        CancellationToken cancellationToken = default)
    {
        var path = ValidatePath(hardenedPath);
        return Schedule(() =>
        {
            lock (_gate)
            {
                var value = Resolve(seed, 4); EnsureCapacity(64);
                using var master = KeyDerivation.Slip10Master(value.Value.Span);
                return new DerivationKeyHandle(_session, StoreOwned(5, KeyDerivation.Slip10Children(master.Span, path)));
            }
        }, cancellationToken);
    }

    public Task<DerivationKeyHandle> DeriveKeyAsync(DerivationKeyHandle parent, IReadOnlyList<uint> hardenedPath,
        CancellationToken cancellationToken = default)
    {
        var path = ValidatePath(hardenedPath);
        return Schedule(() =>
        {
            lock (_gate)
            {
                var value = Resolve(parent, 5); EnsureCapacity(64);
                return new DerivationKeyHandle(_session, StoreOwned(5, KeyDerivation.Slip10Children(value.Value.Span, path)));
            }
        }, cancellationToken);
    }

    private static uint[] ValidatePath(IReadOnlyList<uint> path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Count > 64) throw new ArgumentException("SLIP10 paths are limited to 64 child indexes.", nameof(path));
        var snapshot = path.ToArray();
        if (snapshot.Any(index => (index & 0x80000000) == 0)) throw new ArgumentException("Ed25519 SLIP10 requires hardened child indexes.", nameof(path));
        return snapshot;
    }

    public Task<SigningKeyHandle> CreateSigningKeyAsync(DerivationKeyHandle source, CancellationToken cancellationToken = default) => Schedule(() =>
    {
        lock (_gate)
        {
            var key = Resolve(source, 5);
            return new SigningKeyHandle(_session, StoreOwned(2, SecureBuffer.Copy(key.Value.Span[..32])));
        }
    }, cancellationToken);

    public SigningKeyHandle ImportSigningSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != 32) throw new ArgumentOutOfRangeException(nameof(seed));
        lock (_gate) { EnsureReady(); return new(_session, StoreOwned(2, SecureBuffer.Copy(seed))); }
    }

    public X25519KeyHandle ImportX25519Key(ReadOnlySpan<byte> scalar)
    {
        if (scalar.Length != 32) throw new ArgumentOutOfRangeException(nameof(scalar));
        lock (_gate) { EnsureReady(); return new(_session, StoreOwned(6, SecureBuffer.Copy(scalar))); }
    }

    public Task<X25519KeyHandle> GenerateX25519KeyAsync(CancellationToken cancellationToken = default) => Schedule(() =>
    {
        lock (_gate)
        {
            EnsureReady(); EnsureCapacity(32); var scalar = new SecureBuffer(32);
            unsafe { Sodium.randombytes_buf(scalar.Pointer, 32); }
            return new X25519KeyHandle(_session, StoreOwned(6, scalar));
        }
    }, cancellationToken);

    public Task<byte[]> GetPublicKeyAsync(X25519KeyHandle key, CancellationToken cancellationToken = default) => Schedule(() =>
    {
        lock (_gate)
        {
            var value = Resolve(key, 6); var result = new byte[32];
            unsafe { fixed (byte* output = result) Sodium.Check(Sodium.crypto_scalarmult_curve25519_base(output, value.Value.Pointer)); }
            return result;
        }
    }, cancellationToken);

    // Takes ownership on success and zero/releases on every failed insertion.
    private Guid StoreOwned(byte kind, SecureBuffer value)
    {
        try
        {
            EnsureCapacity(value.Length); var id = Guid.NewGuid();
            _entries.Add(id, new Entry(kind, value)); return id;
        }
        catch { value.Dispose(); throw; }
    }
}
