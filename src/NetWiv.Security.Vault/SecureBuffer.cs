using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NetWiv.Security.Vault;

// Only used under its owner's operation lock or as a worker-local temporary.
internal sealed unsafe class SecureBuffer : SafeHandle
{
    internal SecureBuffer(int length) : base(0, true)
    {
        Sodium.EnsureInitialized();
        Length = length;
        SetHandle(Sodium.sodium_malloc((nuint)Math.Max(length, 1)));
        if (IsInvalid) throw new OutOfMemoryException();
        if (Sodium.sodium_mlock(handle, (nuint)Math.Max(length, 1)) != 0)
        {
            Dispose();
            throw new CryptographicException("The operating system refused to lock vault secret memory.");
        }
        Sodium.sodium_memzero(handle, (nuint)Math.Max(length, 1));
    }

    internal int Length { get; }
    public override bool IsInvalid => handle == 0;
    internal byte* Pointer => (byte*)handle;
    internal Span<byte> Span => new(Pointer, Length);
    internal static SecureBuffer Copy(ReadOnlySpan<byte> value)
    {
        var result = new SecureBuffer(value.Length);
        value.CopyTo(result.Span);
        return result;
    }

    protected override bool ReleaseHandle()
    {
        // sodium_free performs its own non-optimizable zeroing as well.
        Sodium.sodium_memzero(handle, (nuint)Math.Max(Length, 1));
        Sodium.sodium_free(handle);
        return true;
    }
}
