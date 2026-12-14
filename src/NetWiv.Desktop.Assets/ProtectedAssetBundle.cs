using System.Buffers.Binary;
using System.Collections.Frozen;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace NetWiv.Desktop.Assets;

/// <summary>Builds an authenticated snapshot for local serving. A key shipped with an app is recoverable.</summary>
public static class ProtectedAssetBundle
{
    // V1: magic, sealed Brotli records, sealed index, little-endian sealed index size.
    // The index authenticates the entire ordered payload, including the magic, before any URL is served.
    private static ReadOnlySpan<byte> Magic => "NWAB\x01"u8;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Overhead = NonceSize + TagSize;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    /// <summary>Writes a bundle using a 32-byte key. Leaves the output open. Use a fresh key per build.</summary>
    public static void Write(Stream output, IEnumerable<AssetFile> files, ReadOnlySpan<byte> key,
        AssetBundleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(files);
        CheckKey(key);
        options ??= new();
        AssetBundle.Validate(options);
        using var cipher = new AesGcm(key, TagSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var index = new MemoryStream();
        using var writer = new BinaryWriter(index, Utf8, leaveOpen: true);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;

        output.Write(Magic);
        hash.AppendData(Magic);
        foreach (var file in files)
        {
            ArgumentNullException.ThrowIfNull(file);
            var type = file.ContentType ?? AssetBundle.Mime(file.Path);
            ValidateEntry(file.Path, type, file.Content.Length, paths.Count, ref total, options);
            if (!paths.Add(file.Path)) throw new InvalidDataException("Duplicate asset path.");

            using var compressed = new MemoryStream();
            using (var brotli = new BrotliStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                brotli.Write(file.Content.Span);
            var record = Seal(cipher, compressed, default);
            output.Write(record);
            hash.AppendData(record);
            writer.Write(file.Path);
            writer.Write(type);
            writer.Write(file.Content.Length);
            writer.Write(record.Length);
        }

        writer.Flush();
        var manifest = Seal(cipher, index, hash.GetHashAndReset());
        output.Write(manifest);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, manifest.Length);
        output.Write(length);
    }

    internal static FrozenDictionary<string, Lazy<AssetFile>> Open(ReadOnlyMemory<byte> bundle,
        ReadOnlySpan<byte> key, AssetBundleOptions options)
    {
        CheckKey(key);
        if (bundle.Length < Magic.Length + Overhead + sizeof(int) || !bundle.Span.StartsWith(Magic))
            throw new InvalidDataException("Invalid protected bundle header.");
        int size = BinaryPrimitives.ReadInt32LittleEndian(bundle.Span[^sizeof(int)..]);
        if (size < Overhead || size > bundle.Length - Magic.Length - sizeof(int))
            throw new InvalidDataException("Invalid protected bundle index size.");

        int end = bundle.Length - sizeof(int) - size;
        var payload = bundle[..end].ToArray();
        var secret = key.ToArray();
        var index = Unseal(secret, bundle.Span.Slice(end, size), SHA256.HashData(payload));
        using var stream = new MemoryStream(index, writable: false);
        using var reader = new BinaryReader(stream, Utf8);
        var files = new Dictionary<string, Lazy<AssetFile>>(StringComparer.Ordinal);
        int offset = Magic.Length;
        long total = 0;
        while (stream.Position < stream.Length)
        {
            string path = reader.ReadString();
            string type = reader.ReadString();
            int length = reader.ReadInt32();
            int stored = reader.ReadInt32();
            ValidateEntry(path, type, length, files.Count, ref total, options);
            if (stored < Overhead || stored > end - offset)
                throw new InvalidDataException("Invalid protected asset size.");
            var record = payload.AsMemory(offset, stored);
            if (!files.TryAdd(path, new Lazy<AssetFile>(() => Decode(secret, record, path, type, length))))
                throw new InvalidDataException("Duplicate asset path.");
            offset += stored;
        }
        if (offset != end) throw new InvalidDataException("Unreferenced protected asset data.");
        return files.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static AssetFile Decode(byte[] key, ReadOnlyMemory<byte> record, string path, string type, int length)
    {
        var compressed = Unseal(key, record.Span, default);
        // BrotliDecoder needs output space even to consume an empty stream's end marker.
        var content = new byte[Math.Max(1, length)];
        using var decoder = new BrotliDecoder();
        var status = decoder.Decompress(compressed, content, out int consumed, out int written);
        if (status != System.Buffers.OperationStatus.Done || written != length || consumed != compressed.Length)
            throw new InvalidDataException("Invalid protected asset compression.");
        return new(path, content.AsMemory(0, length), type);
    }

    private static byte[] Seal(AesGcm cipher, MemoryStream source, ReadOnlySpan<byte> associatedData)
    {
        var result = new byte[checked((int)source.Length + Overhead)];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        cipher.Encrypt(nonce, source.GetBuffer().AsSpan(0, (int)source.Length), result.AsSpan(Overhead),
            result.AsSpan(NonceSize, TagSize), associatedData);
        return result;
    }

    private static byte[] Unseal(byte[] key, ReadOnlySpan<byte> record, ReadOnlySpan<byte> associatedData)
    {
        var bytes = new byte[record.Length - Overhead];
        using var cipher = new AesGcm(key, TagSize);
        cipher.Decrypt(record[..NonceSize], record[Overhead..], record.Slice(NonceSize, TagSize), bytes, associatedData);
        return bytes;
    }

    private static void CheckKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32) throw new ArgumentException("A 32-byte key is required.", nameof(key));
    }

    private static void ValidateEntry(string path, string type, int length, int count, ref long total, AssetBundleOptions options)
    {
        AssetBundle.ValidatePath(path);
        AssetBundle.ValidateHeader(type);
        if (count >= options.MaximumFileCount || length < 0 || length > options.MaximumFileBytes ||
            length > options.MaximumTotalBytes - total)
            throw new InvalidDataException("The asset bundle exceeds its configured limits.");
        total += length;
    }
}
