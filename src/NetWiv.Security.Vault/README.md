# NetWiv.Security.Vault

Backend-only .NET secret storage with a direct, source-generated libsodium C ABI.
It has no Rust or Cargo dependency. This component deliberately introduces a new
snapshot format and API; it cannot read IOTA Stronghold snapshots. There is no
Stronghold command facade or private-key/seed export. The adopted English BIP39,
Ed25519 SLIP10 and X25519 public-key procedures have typed backend APIs below.

```csharp
// Obtain password bytes without constructing an immutable string where possible.
// Erasing the caller's input is the caller's responsibility.
await using var vault = await SecretVault.CreateAsync(path, passwordBytes);
CredentialHandle credential = vault.StoreCredential(credentialBytes);
vault.UseCredential(credential, secret => UseSynchronously(secret));
SigningKeyHandle key = await vault.GenerateSigningKeyAsync();
byte[] publicKey = await vault.GetPublicKeyAsync(key);
byte[] signature = await vault.SignAsync(key, message);
await vault.CommitAsync();
```

The namespace is `NetWiv.Security.Vault`. Open an existing file with `OpenAsync`.
Keep a handle's public `Id` to resolve a fresh typed handle after opening with
`GetCredential` or `GetSigningKey`; the corresponding ID lists support discovery.
Handles belong to one open session. Deleted IDs are never reused. A handle from
another session, a deleted entry, or the wrong secret type is rejected. This is
an operation capability inside a trusted backend, not a sandbox against backend
code. Frontends receive only the explicit application operations selected by the
backend's authorization policy. Do not expose this API directly over IPC.

`StoreCredential` accepts at most 64 KiB. The vault permits at most 128 entries
and a 1 MiB serialized payload. Actual usable capacity also depends on the OS
locked-memory allowance. The callback receives a borrowed span and cannot await;
it must return promptly and must not retain a pointer or copy a secret unless
the application intentionally accepts that copy's lifetime. Other vault methods
reject synchronous reentry from a callback. Dispose within a callback closes the
session and defers release until the callback returns. Dispose on another thread
blocks until an active operation finishes. Do not block a callback waiting for
another thread's vault operation or disposal: that would deadlock its own lease.

KDF, signing, generation and disk operations run on a worker with a component-wide
limit of two concurrent workers. Operations within each session are serialized.
SignAsync borrows its message memory until completion; callers must not mutate it
during that time. Cancellation is checked before starting work and before the
atomic replacement; libsodium calls already in progress are not interruptible.
Commit cancellation or failure before replacement leaves the previous snapshot
intact and keeps session changes available for retry. Cancellation after
replacement cannot roll back a successful commit. Disposal does not auto-commit.

## Mnemonics and deterministic derivation

```csharp
MnemonicHandle mnemonic = await vault.GenerateMnemonicAsync(entropyBits: 256);
vault.UseMnemonic(mnemonic, phrase => ShowExplicitBackupSynchronously(phrase));
SeedHandle seed = await vault.RecoverSeedAsync(mnemonic, nfkdPassphraseUtf8);
DerivationKeyHandle node = await vault.DeriveKeyAsync(seed, [0x80000000u, 0x80000001u]);
SigningKeyHandle signing = await vault.CreateSigningKeyAsync(node);
byte[] signature = await vault.SignAsync(signing, message);
```

This replaces the procedures actually selected by the retired implementation:
English BIP39 generation/recovery, random SLIP10 seed creation, Ed25519 SLIP10
derivation from seed or extended private key, Ed25519 signing/public keys, and
X25519 public keys. It does not recreate the old snapshot/record-path protocol.

Generation accepts the standard 128/160/192/224/256 entropy sizes and defaults
to 256 bits. `ImportMnemonic` verifies canonical lower-case English words, single
ASCII spaces, word count and checksum. Generated phrases stay in guarded memory;
the explicit `UseMnemonic` backup callback has the same lease rules as credentials.
`RecoverSeedAsync` uses PBKDF2-HMAC-SHA512, 2048 iterations, 64 output bytes and
the `mnemonic` salt prefix. **The passphrase must already be NFKD-normalized
UTF-8.** ASCII input is already normalized. Unicode callers must normalize before
calling; UTF-8 validity is checked, normalization itself is not. This deliberate
byte-input contract avoids internally constructing an immutable secret string.
Passing non-normalized bytes can derive a different seed. The component does
not promise erasure of copies created by a caller's normalizer or UI.

`ImportSeed` and `GenerateSeedAsync` accept 16..64 bytes. SLIP10 uses the standard
`ed25519 seed` HMAC-SHA512 master step and hardened child layout; non-hardened
indexes are rejected and paths are limited to 64 components. Pass the actual
hardened uint indexes, with bit 31 set. Extended keys retain both private seed
and chain code in guarded memory. `DeriveKeyAsync` overloads accept a seed or an
existing derived key. `CreateSigningKeyAsync` explicitly copies the derived
32-byte private seed into an independent signing handle; deleting either record
does not implicitly delete the other. There is no private or chain-code export.

`ImportSigningSeed`, `ImportX25519Key` and `GenerateX25519KeyAsync` are explicit
trusted-backend operations. X25519 public extraction uses libsodium's scalar-base
primitive; no generic curve arithmetic or key-agreement protocol is implemented
here. `ListSecrets` exposes only IDs and typed record kinds, and typed Get methods
resolve new handles after reopening. Deletion and session ownership apply to all
handle types. These APIs are not automatically exposed to frontend documents.

SHA256, HMAC-SHA512 and PBKDF2 use .NET/provider primitives; curve operations and
snapshot encryption use the pinned libsodium ABI. The English wordlist is public
data from [python-mnemonic v0.21](https://github.com/trezor/python-mnemonic/tree/v0.21),
SHA-256 `2f5eed53a4727b4bf8880d8f3f199efc90e58503646d9ff8eff3a2ed3b24dbda`.
The original MIT license is included under `third-party-notices/bip39/`; no Python
package or runtime is required. The wordlist has a scoped LF attribute to preserve
the pinned bytes. The algorithm composition is owned implementation of
[BIP39](https://github.com/bitcoin/bips/blob/master/bip-0039.mediawiki) and
[SLIP10](https://github.com/satoshilabs/slips/blob/master/slip-0010.md), not copied
reference code.

## Native dependency and distribution

The runtime requires **libsodium 1.0.22**, with an exact version check. Its C
implementation is the crypto provider; NetWiv does not implement crypto
primitives. The existing `native/dependency-lock.json` pins upstream source,
archive and license hashes. Windows upstream archive:

- [Official 1.0.22 release](https://github.com/jedisct1/libsodium/releases/tag/1.0.22-RELEASE)
- Archive `libsodium-1.0.22-msvc.zip`, SHA-256
  `3e03a726fac4bc09cb61d8f29d658ef7a5eca0811de59082130414f7ca2e4279`.
- Extract `libsodium/x64/Release/v143/dynamic/libsodium.dll` for win-x64.
- ISC license: included under `native-notices/libsodium/` in the NuGet package.

Maintainers must verify release inputs against the lock and original signatures,
build the Linux/macOS C library without Cargo, review its native dependency
closure (including any selected Windows C runtime requirement), and supply
prebuilt assets. This project does not download or compile native libraries
during consumer restore/build. Monitor upstream security advisories and update
the lock, exact runtime check, notices and tests together for security releases.

For a local build/test, pass an absolute `NetWivSodiumLibraryPath`; the selected
library is copied transitively to build/publish output. For a package containing
one native asset also set `NetWivSodiumRuntimeIdentifier`. For the supported
release package, use `NetWivSodiumNativeAssetsDirectory`, containing exactly the
reviewed distribution tree:

```text
runtimes/win-x64/native/libsodium.dll
runtimes/linux-x64/native/libsodium.so
runtimes/osx-arm64/native/libsodium.dylib
```

All three library paths are required when this release property is set. Native
companion files in that directory are also packed. Ordinary NuGet RID selection
copies matching native assets to consumers, including NativeAOT publish. A package
without those assets requires a separately installed prebuilt library and is not
a self-contained distribution. The loader uses assembly and safe OS library
directories, excluding an arbitrary current working directory. Missing native
assets and version mismatches fail clearly during initialization; no managed or
unencrypted fallback exists. Run release validation on every included RID;
Windows-only execution does not validate Linux/macOS library ABI or packaging.

## Snapshot construction

Version 1 uses one authenticated final secretstream message per snapshot. The
format is a component implementation detail, not a compatibility promise.

| Offset | Bytes | Meaning |
| --- | --- | --- |
| 0 | 8 | `NWVAULT` followed by zero |
| 8 | 4 | little-endian format version 1 |
| 12 | 8 | Argon2id v1.3 operations limit |
| 20 | 8 | memory limit in bytes |
| 28 | 16 | random KDF salt |
| 44 | 24 | fresh libsodium secretstream header |
| 68 | variable | authenticated ciphertext plus 17 bytes overhead |

Version fixes Argon2id v1.3 (algorithm ID 2), KDF output size 32 and secretstream
XChaCha20-Poly1305. New files use two Argon2id passes and 64 MiB. Before KDF or
payload allocation, readers bound total size and accept only 2..6 passes and
64..256 MiB. Password inputs are bounded to 1..1024 bytes; applications should
choose strong passwords. A 32-byte snapshot key is separated from the password
KDF root using libsodium `crypto_kdf`, subkey ID 1, context `NWVAULT1`; the root is
then released. There is no envelope/wrapping key reused for another purpose.
Every commit uses secretstream's fresh random header and authenticates all 68
header bytes as additional data. Readers require successful authentication and
`TAG_FINAL` before parsing or publishing any entries.

The plaintext is a 4-byte entry count, followed by records of 16-byte .NET Guid,
one-byte type, 4-byte length and secret bytes. Types are 1 credential, 2 Ed25519
signing seed, 3 canonical English BIP39 mnemonic, 4 derivation seed, 5 Ed25519
SLIP10 extended key, and 6 X25519 private scalar.
Integers are little-endian. Duplicate/empty IDs, unknown types, invalid lengths,
oversized counts, short records and trailing plaintext are rejected. Signing
entries store 32-byte seeds; expanded signing keys exist only for an operation.
Mnemonic lengths/checksums, seed lengths, 64-byte extended keys and 32-byte X25519
scalars are validated before publishing a loaded session.

One session holds an OS-backed `.lock` file with exclusive sharing. Cooperating
.NET processes cannot concurrently write the same normalized path. The lock file
is intentionally retained after close to avoid deleting a lock inode while
another process opens it. A unique exclusive sibling temporary file receives
ciphertext only, is flushed to disk, then replaces the target with same-directory
rename. Unix files are created with mode 0600; Windows inherits the trusted
parent directory ACL. Use a private directory on a local filesystem and a stable
path without symlink/hardlink aliases. File locks are cooperative; hostile
same-user processes or writable parent directories are outside this boundary.

Replacement prevents partial old/new files on the tested local filesystem. This
does not guarantee power-loss durability of directory metadata on every OS or
filesystem: there is no directory fsync, and network filesystems have different
rename/locking behavior. An abrupt process exit can leave a sibling ciphertext
temporary file. The original remains intact before replacement; after replacement
the new snapshot is authoritative. Recovery and rollback protection are not
provided; an attacker can restore an older authentic snapshot or delete files.

## Memory and security boundary

Passwords are synchronously copied from caller spans to `sodium_malloc` guarded
unmanaged memory before asynchronous work. Persistent secrets, keys, expanded
keys, plaintext snapshot buffers and secretstream state use the same allocation.
Every allocation explicitly checks `sodium_mlock`; refusal fails closed. All
release/failure paths zero with `sodium_memzero` then `sodium_free`; SafeHandle
also provides eventual cleanup if an owner is abandoned. Input copies that the
caller or a JS/managed boundary already created remain the caller's concern.
The component does not expose an API returning credential bytes or private keys
in managed arrays. Public keys, signatures, IDs and ciphertext use managed memory.

Guarded allocation and locking are defense in depth. They do not protect against
debuggers, compromised backend code, pointer misuse, CPU/stack/register copies,
hibernation, kernel dumps, BCL crypto-provider temporary copies, or every
library-internal KDF allocation. There is no
claim that all process plaintext is erased, that deleted disk sectors are wiped,
or that the .NET wrapper and new framing have received an independent security
audit. Functional tests and upstream audited primitives do not constitute that
audit. Validate the integration and obtain independent review before depending on
this new component for high-value secrets.

Primary references: [password KDF](https://doc.libsodium.org/password_hashing/default_phf),
[secretstream](https://libsodium.gitbook.io/doc/secret-key_cryptography/secretstream),
[secure memory](https://doc.libsodium.org/memory_management),
[signatures](https://libsodium.gitbook.io/doc/public-key_cryptography/public-key_signatures).

## Reproducible checks

```powershell
dotnet run --project tests/NetWiv.Security.Vault.Tests -c Release -p:NetWivSodiumLibraryPath=<absolute-library-path>
dotnet publish tests/NetWiv.Security.Vault.Tests -c Release -r win-x64 -p:PublishAot=true -p:NetWivSodiumLibraryPath=<absolute-library-path> -o artifacts/vault-aot
./artifacts/vault-aot/NetWiv.Security.Vault.Tests.exe
```

Use the host RID and executable name for Linux/macOS. The same runner exercises
official Argon2id, RFC8032, RFC7748, BIP39 and SLIP10 numerical vectors,
signature/reload behavior, generic
credential lifetimes, malformed authenticated payloads, header/ciphertext changes,
wrong passwords, truncation, resource bounds, cancellation and replacement
failure, subprocess exits before/after replacement, concurrent borrowing/disposal,
and a second process trying to open an already held writer lock. The normalized
Unicode KDF fixture uses the official Japanese BIP39 vector to exercise the
shared PBKDF2 phase; it does not imply public Japanese mnemonic support. It writes only
synthetic temporary fixtures and prints functional outcomes. It does not collect
or retain environment inventories or validation reports.
