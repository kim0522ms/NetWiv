using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace NetWiv.Security.Vault;

// Standard composition only: BIP39 and SLIP-0010, with .NET/provider primitives.
internal static class KeyDerivation
{
    private static readonly byte[][] Words = LoadWords();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static byte[][] LoadWords()
    {
        using var stream = typeof(KeyDerivation).Assembly.GetManifestResourceStream("NetWiv.Security.Vault.bip39.english")
            ?? throw new InvalidOperationException("BIP39 English wordlist is missing.");
        using var reader = new StreamReader(stream, Encoding.ASCII);
        // These are public wordlist strings, never a generated secret phrase.
        var words = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length != 2048 || words.Distinct(StringComparer.Ordinal).Count() != 2048 ||
            words.Any(word => word.Length is < 1 or > 8 || word.Any(character => character is < 'a' or > 'z')) ||
            !words.SequenceEqual(words.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Invalid BIP39 English wordlist.");
        return words.Select(Encoding.ASCII.GetBytes).ToArray();
    }

    internal static SecureBuffer Mnemonic(ReadOnlySpan<byte> entropy)
    {
        if (entropy.Length is not (16 or 20 or 24 or 28 or 32)) throw new ArgumentException("BIP39 entropy must contain 128..256 bits in steps of 32.", nameof(entropy));
        using var bits = new SecureBuffer(33);
        entropy.CopyTo(bits.Span);
        using var digest = new SecureBuffer(32);
        SHA256.HashData(entropy, digest.Span);
        bits.Span[entropy.Length] = digest.Span[0];
        var count = (entropy.Length * 8 + entropy.Length / 4) / 11;
        using var indexes = new SecureBuffer(count * 2);
        var length = count - 1;
        for (var word = 0; word < count; word++)
        {
            var index = 0;
            for (var bit = 0; bit < 11; bit++)
            { var position = word * 11 + bit; index = (index << 1) | ((bits.Span[position / 8] >> (7 - position % 8)) & 1); }
            BinaryPrimitives.WriteUInt16LittleEndian(indexes.Span[(word * 2)..], (ushort)index);
            length += Words[index].Length;
        }
        var phrase = new SecureBuffer(length);
        var offset = 0;
        for (var word = 0; word < count; word++)
        {
            if (word != 0) phrase.Span[offset++] = (byte)' ';
            var bytes = Words[BinaryPrimitives.ReadUInt16LittleEndian(indexes.Span[(word * 2)..])];
            bytes.CopyTo(phrase.Span[offset..]); offset += bytes.Length;
        }
        return phrase;
    }

    internal static void ValidateMnemonic(ReadOnlySpan<byte> phrase)
    {
        if (phrase.Length is < 1 or > 215 || phrase[0] == ' ' || phrase[^1] == ' ')
            throw new ArgumentException("Invalid canonical English BIP39 mnemonic.", nameof(phrase));
        var count = 1;
        for (var index = 0; index < phrase.Length; index++)
        {
            if (phrase[index] == ' ') { count++; if (phrase[index - 1] == ' ') throw new ArgumentException("Mnemonic requires single ASCII spaces.", nameof(phrase)); }
            else if (phrase[index] is < (byte)'a' or > (byte)'z') throw new ArgumentException("Mnemonic requires the English BIP39 wordlist.", nameof(phrase));
        }
        if (count is not (12 or 15 or 18 or 21 or 24)) throw new ArgumentException("Invalid BIP39 word count.", nameof(phrase));
        using var bits = new SecureBuffer(33);
        var offset = 0;
        for (var word = 0; word < count; word++)
        {
            var remainder = phrase[offset..]; var end = remainder.IndexOf((byte)' ');
            var value = end < 0 ? remainder : remainder[..end];
            var index = FindWord(value);
            if (index < 0) throw new ArgumentException("Unknown BIP39 English word.", nameof(phrase));
            offset += value.Length + 1;
            for (var bit = 0; bit < 11; bit++)
            { var position = word * 11 + bit; bits.Span[position / 8] |= (byte)(((index >> (10 - bit)) & 1) << (7 - position % 8)); }
        }
        var entropyLength = count * 4 / 3;
        using var digest = new SecureBuffer(32);
        SHA256.HashData(bits.Span[..entropyLength], digest.Span);
        var shift = 8 - entropyLength / 4;
        if ((bits.Span[entropyLength] >> shift) != (digest.Span[0] >> shift))
            throw new ArgumentException("Invalid BIP39 mnemonic checksum.", nameof(phrase));
    }

    private static int FindWord(ReadOnlySpan<byte> value)
    {
        var lower = 0; var upper = Words.Length - 1;
        while (lower <= upper)
        {
            var middle = lower + (upper - lower) / 2;
            var comparison = value.SequenceCompareTo(Words[middle]);
            if (comparison == 0) return middle;
            if (comparison < 0) upper = middle - 1; else lower = middle + 1;
        }
        return -1;
    }

    internal static SecureBuffer Bip39Seed(ReadOnlySpan<byte> canonicalMnemonic, ReadOnlySpan<byte> nfkdPassphraseUtf8)
    {
        ValidateMnemonic(canonicalMnemonic);
        return Bip39Pbkdf2(canonicalMnemonic, nfkdPassphraseUtf8);
    }

    internal static SecureBuffer Bip39Pbkdf2(ReadOnlySpan<byte> nfkdMnemonicUtf8, ReadOnlySpan<byte> nfkdPassphraseUtf8)
    {
        if (nfkdMnemonicUtf8.Length is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(nfkdMnemonicUtf8));
        if (nfkdPassphraseUtf8.Length > 1024) throw new ArgumentOutOfRangeException(nameof(nfkdPassphraseUtf8));
        StrictUtf8.GetCharCount(nfkdMnemonicUtf8);
        StrictUtf8.GetCharCount(nfkdPassphraseUtf8); // Validate UTF-8 without making an immutable secret string.
        using var salt = new SecureBuffer(8 + nfkdPassphraseUtf8.Length);
        "mnemonic"u8.CopyTo(salt.Span); nfkdPassphraseUtf8.CopyTo(salt.Span[8..]);
        var result = new SecureBuffer(64);
        try { Rfc2898DeriveBytes.Pbkdf2(nfkdMnemonicUtf8, salt.Span, result.Span, 2048, HashAlgorithmName.SHA512); return result; }
        catch { result.Dispose(); throw; }
    }

    internal static SecureBuffer Slip10Master(ReadOnlySpan<byte> seed)
    {
        if (seed.Length is < 16 or > 64) throw new ArgumentOutOfRangeException(nameof(seed));
        var result = new SecureBuffer(64);
        try { HMACSHA512.HashData("ed25519 seed"u8, seed, result.Span); return result; }
        catch { result.Dispose(); throw; }
    }

    internal static SecureBuffer Slip10Children(ReadOnlySpan<byte> parent, ReadOnlySpan<uint> path)
    {
        if (parent.Length != 64 || path.Length > 64) throw new ArgumentException("Invalid SLIP10 extended key or path.");
        foreach (var index in path) if ((index & 0x80000000) == 0) throw new ArgumentException("Ed25519 SLIP10 requires hardened child indexes.", nameof(path));
        var result = SecureBuffer.Copy(parent);
        try
        {
            using var data = new SecureBuffer(37); using var next = new SecureBuffer(64);
            foreach (var index in path)
            {
                result.Span[..32].CopyTo(data.Span[1..]);
                BinaryPrimitives.WriteUInt32BigEndian(data.Span[33..], index);
                HMACSHA512.HashData(result.Span[32..], data.Span, next.Span);
                next.Span.CopyTo(result.Span);
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
