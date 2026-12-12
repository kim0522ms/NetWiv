using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NetWiv.Security.Vault;

internal static unsafe partial class Sodium
{
    internal const string Version = "1.0.22";
    private const string Library = "netwiv-vault-sodium";

    static Sodium()
    {
        NativeLibrary.SetDllImportResolver(typeof(Sodium).Assembly, Resolve);
        try
        {
            if (sodium_init() < 0) throw new CryptographicException("libsodium initialization failed.");
            if (Marshal.PtrToStringUTF8(sodium_version_string()) != Version)
                throw new PlatformNotSupportedException($"The vault requires libsodium {Version}; install the pinned native asset.");
        }
        catch (DllNotFoundException error)
        {
            throw new PlatformNotSupportedException($"The vault requires the prebuilt libsodium {Version} native library for this platform.", error);
        }
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return 0;
        var filename = OperatingSystem.IsWindows() ? "libsodium.dll" : OperatingSystem.IsMacOS() ? "libsodium.dylib" : "libsodium.so";
        // Deliberately exclude the current working directory and arbitrary environment overrides.
        return NativeLibrary.Load(filename, assembly, DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories);
    }

    internal static void EnsureInitialized() { }
    internal static void Check(int result)
    {
        if (result != 0) throw new CryptographicException("The vault cryptographic operation failed.");
    }

    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int sodium_init();
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial nint sodium_version_string();
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial nint sodium_malloc(nuint size);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void sodium_free(nint pointer);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int sodium_mlock(nint pointer, nuint size);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void sodium_memzero(nint pointer, nuint size);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial void randombytes_buf(byte* pointer, nuint size);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_pwhash(byte* output, ulong length, byte* password, ulong passwordLength, byte* salt, ulong operations, nuint memory, int algorithm);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_kdf_derive_from_key(byte* output, nuint length, ulong id, byte* context, byte* key);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial nuint crypto_secretstream_xchacha20poly1305_statebytes();
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_secretstream_xchacha20poly1305_init_push(byte* state, byte* header, byte* key);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_secretstream_xchacha20poly1305_init_pull(byte* state, byte* header, byte* key);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_secretstream_xchacha20poly1305_push(byte* state, byte* output, ulong* length, byte* message, ulong messageLength, byte* additional, ulong additionalLength, byte tag);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_secretstream_xchacha20poly1305_pull(byte* state, byte* message, ulong* length, byte* tag, byte* input, ulong inputLength, byte* additional, ulong additionalLength);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_sign_seed_keypair(byte* publicKey, byte* secretKey, byte* seed);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_sign_detached(byte* signature, ulong* signatureLength, byte* message, ulong messageLength, byte* secretKey);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_sign_verify_detached(byte* signature, byte* message, ulong messageLength, byte* publicKey);
    [LibraryImport(Library)] [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int crypto_scalarmult_curve25519_base(byte* publicKey, byte* scalar);
}
