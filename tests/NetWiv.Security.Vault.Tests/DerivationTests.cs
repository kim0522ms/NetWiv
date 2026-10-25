using System.Security.Cryptography;
using System.Text;
using NetWiv.Security.Vault;

internal static partial class Program
{
    private const string EnglishMnemonic = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
    private static readonly (uint[] Path, string Private, string Chain, string Public)[] Slip10Vectors =
    [
        ([], "2b4be7f19ee27bbf30c667b642d5f4aa69fd169872f8fc3059c08ebae2eb19e7", "90046a93de5380a72b5e45010748567d5ea02bbf6522f979e05c0d8d8ca9fffb", "a4b2856bfec510abab89753fac1ac0e1112364e7d250545963f135f2a33188ed"),
        ([0x80000000], "68e0fe46dfb67e368c75379acec591dad19df3cde26e63b93a8e704f1dade7a3", "8b59aa11380b624e81507a27fedda59fea6d0b779a778918a2fd3590e16e9c69", "8c8a13df77a28f3445213a0f432fde644acaa215fc72dcdf300d5efaa85d350c"),
        ([0x80000000, 0x80000001], "b1d0bad404bf35da785a64ca1ac54b2617211d2777696fbffaf208f746ae84f2", "a320425f77d1b5c2505a6b1b27382b37368ee640e3557c315416801243552f14", "1932a5270f335bed617d5b935c80aedb1a35bd9fc1e31acafd5372c30f5c1187"),
        ([0x80000000, 0x80000001, 0x80000002], "92a5b23c0b8a99e37d07df3fb9966917f5d06e02ddbd909c7e184371463e9fc9", "2e69929e00b5ab250f49c3fb1c12f252de4fed2c1db88387094a0f8c4c9ccd6c", "ae98736566d30ed0e9d2f4486a64bc95740d89c7db33f52121f8ea8f76ff0fc1"),
        ([0x80000000, 0x80000001, 0x80000002, 0x80000002], "30d1dc7e5fc04c31219ab25a27ae00b50f6fd66622f6e9c913253d6511d1e662", "8f6d87f93d750e0efccda017d662a1b31a266e4a6f5993b15f5c1f07f74dd5cc", "8abae2d66361c879b900d204ad2cc4984fa2aa344dd7ddc46007329ac76c429c"),
        ([0x80000000, 0x80000001, 0x80000002, 0x80000002, 0xbb9aca00], "8f94d394a8e8fd6b1bc2f3f49f5c47e385281d5c17e65324b0f62483e37e8793", "68789923a0cac2cd5a29172a475fe9e0fb14cd6adb5ad98a3fa70333e7afa230", "3c24da049451555d51a7014a37337aa4e12d41e485abccfa46b47dfb2af54b7a"),
    ];

    private static void DerivationKnownAnswers()
    {
        using (var words = typeof(KeyDerivation).Assembly.GetManifestResourceStream("NetWiv.Security.Vault.bip39.english")!)
            Assert(Convert.ToHexString(SHA256.HashData(words)) == "2F5EED53A4727B4BF8880D8F3F199EFC90E58503646D9FF8EFF3A2ED3B24DBDA");
        // Numerical/string fixtures from python-mnemonic v0.21 vectors.json, English zero-entropy vectors.
        foreach (var vector in new[]
        {
            (Length: 16, Phrase: EnglishMnemonic, Seed: "c55257c360c07c72029aebc1b53c05ed0362ada38ead3e3e9efa3708e53495531f09a6987599d18264c1e1c92f2cf141630c7a3c4ab7c81b2f001698e7463b04"),
            (Length: 24, Phrase: string.Join(' ', Enumerable.Repeat("abandon", 17)) + " agent", Seed: "035895f2f481b1b0f01fcf8c289c794660b289981a78f8106447707fdd9666ca06da5a9a565181599b79f53b844d8a71dd9f439c52a3d7b3e8a79c906ac845fa"),
            (Length: 32, Phrase: string.Join(' ', Enumerable.Repeat("abandon", 23)) + " art", Seed: "bda85446c68413707090a52022edd26a1c9462295029f2e60cd7c4f2bbd3097170af7a4d73245cafa9c3cca8d561a7c3de6f5d4a10be8ed2a5e608d68f92fcc8"),
        })
        {
            using var entropy = new SecureBuffer(vector.Length);
            using var phrase = KeyDerivation.Mnemonic(entropy.Span);
            Assert(phrase.Span.SequenceEqual(Encoding.ASCII.GetBytes(vector.Phrase)));
            KeyDerivation.ValidateMnemonic(phrase.Span);
            using var seed = KeyDerivation.Bip39Seed(phrase.Span, "TREZOR"u8);
            Assert(seed.Span.SequenceEqual(Convert.FromHexString(vector.Seed)));
        }
        foreach (var length in new[] { 20, 28 })
        {
            using var entropy = new SecureBuffer(length); entropy.Span.Fill(0x5a);
            using var phrase = KeyDerivation.Mnemonic(entropy.Span);
            KeyDerivation.ValidateMnemonic(phrase.Span);
        }
        // Official BIP39 Japanese fixture, first vector: validates the shared PBKDF2 phase's normalized UTF-8 handling.
        // Public mnemonic generation/import intentionally remains English-only, matching the adopted legacy scope.
        var japanese = string.Join('\u3000', Enumerable.Repeat("あいこくしん", 11)) + "\u3000あおぞら";
        using (var normalized = KeyDerivation.Bip39Pbkdf2(Encoding.UTF8.GetBytes(japanese.Normalize(NormalizationForm.FormKD)),
            Encoding.UTF8.GetBytes("㍍ガバヴァぱばぐゞちぢ十人十色".Normalize(NormalizationForm.FormKD))))
            Assert(normalized.Span.SequenceEqual(Convert.FromHexString("a262d6fb6122ecf45be09c50492b31f92e9beb7d9a845987a02cefda57a15f9c467a17872029a9e92299b5cbdf306e3a0ee620245cbd508959b6cb7ca637bd55")));
        foreach (var phrase in new[] { "abandon", EnglishMnemonic.Replace(" about", " abandon", StringComparison.Ordinal), EnglishMnemonic + " ", " " + EnglishMnemonic,
            EnglishMnemonic.Replace("abandon abandon", "abandon  abandon", StringComparison.Ordinal), EnglishMnemonic.Replace("about", "unknownword", StringComparison.Ordinal) })
            Throws<ArgumentException>(() => KeyDerivation.ValidateMnemonic(Encoding.ASCII.GetBytes(phrase)));
        Throws<ArgumentException>(() => KeyDerivation.Mnemonic(new byte[15]).Dispose());
        Throws<DecoderFallbackException>(() => KeyDerivation.Bip39Seed(Encoding.ASCII.GetBytes(EnglishMnemonic), new byte[] { 0xff }).Dispose());
        using var master = KeyDerivation.Slip10Master(Convert.FromHexString("000102030405060708090a0b0c0d0e0f"));
        foreach (var vector in Slip10Vectors)
        {
            using var key = KeyDerivation.Slip10Children(master.Span, vector.Path);
            Assert(key.Span[..32].SequenceEqual(Convert.FromHexString(vector.Private)));
            Assert(key.Span[32..].SequenceEqual(Convert.FromHexString(vector.Chain)));
        }
        Throws<ArgumentException>(() => KeyDerivation.Slip10Children(master.Span, new uint[] { 0 }).Dispose());
        Throws<ArgumentException>(() => KeyDerivation.Slip10Children(master.Span, Enumerable.Repeat(0x80000000u, 65).ToArray()).Dispose());
    }

    private static async Task DerivationRoundTrip(string path)
    {
        Guid mnemonicId, seedId, derivedId, x25519Id;
        byte[] xPublic;
        using (var vault = await SecretVault.CreateAsync(path, Password))
        {
            var mnemonic = vault.ImportMnemonic(Encoding.ASCII.GetBytes(EnglishMnemonic)); mnemonicId = mnemonic.Id;
            vault.UseMnemonic(mnemonic, phrase => Assert(phrase.SequenceEqual(Encoding.ASCII.GetBytes(EnglishMnemonic))));
            var recovered = await vault.RecoverSeedAsync(mnemonic, "TREZOR"u8);
            var seed = vault.ImportSeed(Convert.FromHexString("000102030405060708090a0b0c0d0e0f")); seedId = seed.Id;
            foreach (var vector in Slip10Vectors)
            {
                var key = await vault.DeriveKeyAsync(seed, vector.Path);
                var signing = await vault.CreateSigningKeyAsync(key);
                Assert((await vault.GetPublicKeyAsync(signing)).SequenceEqual(Convert.FromHexString(vector.Public)));
                var signature = await vault.SignAsync(signing, "derived-message"u8.ToArray());
                Verify(await vault.GetPublicKeyAsync(signing), signature, "derived-message"u8);
                vault.Delete(signing); vault.Delete(key);
            }
            var master = await vault.DeriveKeyAsync(seed, []);
            var child = await vault.DeriveKeyAsync(master, [0x80000000]); derivedId = child.Id;
            vault.Delete(master);
            var imported = vault.ImportSigningSeed(Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60"));
            Assert((await vault.GetPublicKeyAsync(imported)).SequenceEqual(Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a")));
            vault.Delete(imported);
            // RFC7748 section 6.1 Alice public key.
            var x25519 = vault.ImportX25519Key(Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a")); x25519Id = x25519.Id;
            xPublic = await vault.GetPublicKeyAsync(x25519);
            Assert(xPublic.SequenceEqual(Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a")));
            foreach (var bits in new[] { 128, 160, 192, 224, 256 })
            {
                var generated = await vault.GenerateMnemonicAsync(bits);
                vault.UseMnemonic(generated, KeyDerivation.ValidateMnemonic);
                vault.Delete(generated);
            }
            var random = await vault.GenerateSeedAsync(32); vault.Delete(random);
            var randomX = await vault.GenerateX25519KeyAsync(); Assert((await vault.GetPublicKeyAsync(randomX)).Length == 32); vault.Delete(randomX);
            Throws<ArgumentException>(() => vault.DeriveKeyAsync(seed, [1]));
            Throws<ArgumentOutOfRangeException>(() => vault.GenerateSeedAsync(15));
            Throws<ArgumentOutOfRangeException>(() => vault.GenerateMnemonicAsync(129));
            var count = vault.ListSecrets().Count;
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            await ThrowsAsync<OperationCanceledException>(() => vault.RecoverSeedAsync(mnemonic, "sensitive-passphrase"u8, canceled.Token));
            Assert(vault.ListSecrets().Count == count);
            await vault.CommitAsync();
            vault.Delete(recovered); // Disposal without another commit must preserve the committed record.
        }
        using var reopened = await SecretVault.OpenAsync(path, Password);
        Assert(reopened.ListSecrets().Any(item => item.Id == seedId && item.Kind == VaultSecretKind.Seed));
        reopened.UseMnemonic(reopened.GetMnemonic(mnemonicId), phrase => Assert(phrase.SequenceEqual(Encoding.ASCII.GetBytes(EnglishMnemonic))));
        Assert(xPublic.SequenceEqual(await reopened.GetPublicKeyAsync(reopened.GetX25519Key(x25519Id))));
        var promoted = await reopened.CreateSigningKeyAsync(reopened.GetDerivationKey(derivedId));
        Assert((await reopened.GetPublicKeyAsync(promoted)).SequenceEqual(Convert.FromHexString(Slip10Vectors[1].Public)));
    }
}
