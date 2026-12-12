using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NetWiv.Security.Vault;

internal static unsafe class Snapshot
{
    internal const int HeaderLength = 68;
    internal const int MaximumPayload = 1024 * 1024;
    internal const ulong DefaultOperations = 2;
    internal const ulong DefaultMemory = 64 * 1024 * 1024;
    internal const byte FinalTag = 3;
    private static ReadOnlySpan<byte> Magic => "NWVAULT\0"u8;

    internal static byte[] NewHeader()
    {
        var header = new byte[HeaderLength];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(12), DefaultOperations);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(20), DefaultMemory);
        fixed (byte* pointer = header) Sodium.randombytes_buf(pointer + 28, 16);
        // 44..68 is populated by secretstream for each commit.
        return header;
    }

    internal static void ValidateHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length != HeaderLength || !header[..8].SequenceEqual(Magic) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != 1)
            throw new InvalidDataException("Unsupported vault snapshot format.");
        var operations = BinaryPrimitives.ReadUInt64LittleEndian(header[12..]);
        var memory = BinaryPrimitives.ReadUInt64LittleEndian(header[20..]);
        if (operations is < 2 or > 6 || memory is < DefaultMemory or > 256 * 1024 * 1024)
            throw new InvalidDataException("Vault password derivation exceeds the permitted resource policy.");
    }

    internal static SecureBuffer Derive(SecureBuffer password, byte[] header)
    {
        ValidateHeader(header);
        using var root = new SecureBuffer(32);
        fixed (byte* pointer = header)
            Sodium.Check(Sodium.crypto_pwhash(root.Pointer, 32, password.Pointer, (ulong)password.Length,
                pointer + 28, BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(12)),
                (nuint)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(20)), 2)); // Argon2id v1.3, not ALG_DEFAULT.
        var key = new SecureBuffer(32);
        try
        {
            fixed (byte* context = "NWVAULT1"u8)
                Sodium.Check(Sodium.crypto_kdf_derive_from_key(key.Pointer, 32, 1, context, root.Pointer));
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    internal static byte[] Encrypt(SecureBuffer payload, SecureBuffer key, byte[] sourceHeader)
    {
        var result = new byte[HeaderLength + payload.Length + 17];
        sourceHeader.CopyTo(result, 0);
        using var state = new SecureBuffer(checked((int)Sodium.crypto_secretstream_xchacha20poly1305_statebytes()));
        fixed (byte* pointer = result)
        {
            Sodium.Check(Sodium.crypto_secretstream_xchacha20poly1305_init_push(state.Pointer, pointer + 44, key.Pointer));
            Sodium.Check(Sodium.crypto_secretstream_xchacha20poly1305_push(state.Pointer, pointer + HeaderLength,
                null, payload.Pointer, (ulong)payload.Length, pointer, HeaderLength, FinalTag));
        }
        return result;
    }

    internal static SecureBuffer Decrypt(byte[] snapshot, SecureBuffer key)
    {
        if (snapshot.Length < HeaderLength + 17 || snapshot.Length > HeaderLength + MaximumPayload + 17)
            throw new InvalidDataException("Invalid vault snapshot length.");
        var payload = new SecureBuffer(snapshot.Length - HeaderLength - 17);
        try
        {
            using var state = new SecureBuffer(checked((int)Sodium.crypto_secretstream_xchacha20poly1305_statebytes()));
            fixed (byte* pointer = snapshot)
            {
                Sodium.Check(Sodium.crypto_secretstream_xchacha20poly1305_init_pull(state.Pointer, pointer + 44, key.Pointer));
                byte tag;
                Sodium.Check(Sodium.crypto_secretstream_xchacha20poly1305_pull(state.Pointer, payload.Pointer,
                    null, &tag, pointer + HeaderLength, (ulong)(snapshot.Length - HeaderLength), pointer, HeaderLength));
                if (tag != FinalTag) throw new CryptographicException("Vault snapshot is not a final authenticated state.");
            }
            return payload;
        }
        catch { payload.Dispose(); throw; }
    }

    internal static byte[] Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length < HeaderLength + 17 || file.Length > HeaderLength + MaximumPayload + 17)
            throw new InvalidDataException("Invalid vault snapshot length.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new InvalidDataException("Vault snapshot changed while being read.");
        ValidateHeader(bytes.AsSpan(0, HeaderLength));
        return bytes;
    }
}
