namespace NetWiv.Security.Vault;

/// <summary>A session-bound capability. Persist Id, then resolve a new handle after reopening.</summary>
public abstract class SecretHandle
{
    private protected SecretHandle(Guid session, Guid id) { Session = session; Id = id; }
    internal Guid Session { get; }
    public Guid Id { get; }
}

public sealed class CredentialHandle : SecretHandle
{
    internal CredentialHandle(Guid session, Guid id) : base(session, id) { }
}

public sealed class SigningKeyHandle : SecretHandle
{
    internal SigningKeyHandle(Guid session, Guid id) : base(session, id) { }
}

public sealed class MnemonicHandle : SecretHandle
{
    internal MnemonicHandle(Guid session, Guid id) : base(session, id) { }
}

public sealed class SeedHandle : SecretHandle
{
    internal SeedHandle(Guid session, Guid id) : base(session, id) { }
}

public sealed class DerivationKeyHandle : SecretHandle
{
    internal DerivationKeyHandle(Guid session, Guid id) : base(session, id) { }
}

public sealed class X25519KeyHandle : SecretHandle
{
    internal X25519KeyHandle(Guid session, Guid id) : base(session, id) { }
}

public enum VaultSecretKind { Credential = 1, SigningSeed = 2, Bip39Mnemonic = 3, Seed = 4, Slip10Ed25519Key = 5, X25519Key = 6 }
public sealed record SecretDescription(Guid Id, VaultSecretKind Kind);

/// <summary>The borrowed span is valid only until this synchronous callback returns.</summary>
public delegate void SecretReader(scoped ReadOnlySpan<byte> secret);
