using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using NetWiv.Security.Vault;

internal static partial class Program
{
    private static ReadOnlySpan<byte> Password => "synthetic-test-password"u8;
    private static int _passed;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length != 0) return await Child(args);
        var directory = Path.Combine(Path.GetTempPath(), "netwiv-vault-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            KnownAnswers(); Pass("official Argon2id and RFC8032 Ed25519 vectors");
            await RoundTrip(Path.Combine(directory, "roundtrip")); Pass("typed secrets, signatures, commit/reload, stale handles");
            await Tampering(Path.Combine(directory, "tampering")); Pass("password/header/ciphertext/truncation/resource bounds");
            await MalformedPayload(Path.Combine(directory, "payload")); Pass("authenticated malformed payload and final tag rejection");
            await Concurrency(Path.Combine(directory, "concurrency")); Pass("concurrent operations, borrowing and disposal");
            await Atomicity(Path.Combine(directory, "atomic")); Pass("atomic replacement, cancellation, failure, crash boundaries");
            await WriterLock(Path.Combine(directory, "writer")); Pass("cross-process single writer and reopen after release");
            await InputBoundaries(Path.Combine(directory, "boundaries")); Pass("input/capacity bounds, callback failure and cross-vault rejection");
            DerivationKnownAnswers(); Pass("BIP39 and SLIP10 Ed25519 official vectors and invalid inputs");
            await DerivationRoundTrip(Path.Combine(directory, "derivation")); Pass("typed mnemonic/seed/derivation/X25519 lifecycle and persistence");
            Console.WriteLine($"PASS: vault ({_passed} groups)");
            return 0;
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void Pass(string name) { _passed++; Console.WriteLine("PASS: " + name); }
    private static void Assert(bool condition) { if (!condition) throw new Exception("Vault assertion failed."); }
    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }
    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static unsafe void KnownAnswers()
    {
        // Numerical known-answer data: libsodium 1.0.22 test/default/pwhash_argon2id.{c,exp}, first vector.
        var password = Convert.FromHexString("a347ae92bce9f80f6f595a4480fc9c2fe7e7d7148d371e9487d75f5c23008ffae0" +
            "65577a928febd9b1973a5a95073acdbeb6a030cfc0d79caa2dc5cd011cef02c08d" +
            "a232d76d52dfbca38ca8dcbd665b17d1665f7cf5fe59772ec909733b24de97d6f5" +
            "8d220b20c60d7c07ec1fd93c52c31020300c6c1facd77937a597c7a6");
        var salt = Convert.FromHexString("5541fbc995d5c197ba290346d2c559de");
        using var output = new SecureBuffer(155);
        fixed (byte* p = password)
        fixed (byte* s = salt)
            Sodium.Check(Sodium.crypto_pwhash(output.Pointer, 155, p, 127, s, 5, 7256678, 2));
        Assert(Convert.ToHexString(output.Span).Equals(
            "18acec5d6507739f203d1f5d9f1d862f7c2cdac4f19d2bdff64487e60d969e3ced615337b9eec6ac4461c6ca07f0939741e57c24d0005c7ea171a0ee1e7348249d135b38f222e4dad7b9a033ed83f5ca27277393e316582033c74affe2566a2bea47f91f0fd9fe49ece7e1f79f3ad6e9b23e0277c8ecc4b313225748dd2a80f5679534a0700e246a79a49b3f74eb89ec6205fe1eeb941c73b1fcf1", StringComparison.OrdinalIgnoreCase));
        // RFC8032 section 7.1 TEST 1: empty message.
        using var seed = SecureBuffer.Copy(Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60"));
        using var secret = new SecureBuffer(64);
        var publicKey = new byte[32]; var signature = new byte[64];
        fixed (byte* pk = publicKey)
        fixed (byte* sig = signature)
        {
            Sodium.Check(Sodium.crypto_sign_seed_keypair(pk, secret.Pointer, seed.Pointer));
            Sodium.Check(Sodium.crypto_sign_detached(sig, null, null, 0, secret.Pointer));
            Assert(Sodium.crypto_sign_verify_detached(sig, null, 0, pk) == 0);
        }
        Assert(Convert.ToHexString(publicKey).Equals("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a", StringComparison.OrdinalIgnoreCase));
        Assert(Convert.ToHexString(signature).Equals("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b", StringComparison.OrdinalIgnoreCase));
        using var zero = new SecureBuffer(32);
        zero.Span.Fill(0xab);
        Sodium.sodium_memzero((nint)zero.Pointer, 32);
        Assert(zero.Span.SequenceEqual(new byte[32]));
    }

    private static async Task RoundTrip(string path)
    {
        CredentialHandle credential;
        SigningKeyHandle signing;
        byte[] publicKey; byte[] signature;
        using (var vault = await SecretVault.CreateAsync(path, Password))
        {
            credential = vault.StoreCredential("synthetic-secret"u8);
            signing = await vault.GenerateSigningKeyAsync();
            vault.UseCredential(credential, secret => Assert(secret.SequenceEqual("synthetic-secret"u8)));
            publicKey = await vault.GetPublicKeyAsync(signing);
            signature = await vault.SignAsync(signing, "message"u8.ToArray());
            Verify(publicKey, signature, "message"u8);
            await vault.CommitAsync();
            var first = File.ReadAllBytes(path);
            Assert(first.AsSpan().IndexOf("synthetic-secret"u8) < 0);
            await vault.CommitAsync();
            Assert(!first.SequenceEqual(File.ReadAllBytes(path)));
            await ThrowsAsync<IOException>(() => SecretVault.CreateAsync(path, Password));
        }
        using (var reopened = await SecretVault.OpenAsync(path, Password))
        {
            Assert(reopened.GetCredentialIds().SequenceEqual([credential.Id]));
            Assert(reopened.GetSigningKeyIds().SequenceEqual([signing.Id]));
            Throws<ArgumentException>(() => reopened.UseCredential(credential, _ => { }));
            reopened.UseCredential(reopened.GetCredential(credential.Id), secret => Assert(secret.SequenceEqual("synthetic-secret"u8)));
            Assert(publicKey.SequenceEqual(await reopened.GetPublicKeyAsync(reopened.GetSigningKey(signing.Id))));
            Assert(signature.SequenceEqual(await reopened.SignAsync(reopened.GetSigningKey(signing.Id), "message"u8.ToArray())));
            Throws<ArgumentException>(() => reopened.GetCredential(signing.Id));
            var handle = reopened.GetCredential(credential.Id);
            reopened.Delete(handle);
            Throws<ArgumentException>(() => reopened.UseCredential(handle, _ => { }));
            await reopened.CommitAsync();
            reopened.Dispose(); reopened.Dispose();
            Throws<ObjectDisposedException>(() => reopened.GetCredentialIds());
        }
        using (var final = await SecretVault.OpenAsync(path, Password)) Assert(final.GetCredentialIds().Count == 0);
    }

    private static unsafe void Verify(byte[] publicKey, byte[] signature, ReadOnlySpan<byte> message)
    {
        fixed (byte* pk = publicKey)
        fixed (byte* sig = signature)
        fixed (byte* msg = message)
            Assert(Sodium.crypto_sign_verify_detached(sig, msg, (ulong)message.Length, pk) == 0);
    }

    private static async Task Tampering(string path)
    {
        using (var vault = await SecretVault.CreateAsync(path, Password))
        { vault.StoreCredential("private"u8); await vault.CommitAsync(); }
        var original = File.ReadAllBytes(path);
        await ThrowsAsync<CryptographicException>(() => SecretVault.OpenAsync(path, "wrong"u8));
        Assert(original.SequenceEqual(File.ReadAllBytes(path)));
        foreach (var index in new[] { 0, 8, 12, 20, 28, 44, 67, 68, original.Length - 1 })
        {
            var changed = original.ToArray(); changed[index] ^= 1;
            File.WriteAllBytes(path, changed);
            await ThrowsAsync<Exception>(() => SecretVault.OpenAsync(path, Password));
            Assert(changed.SequenceEqual(File.ReadAllBytes(path)));
        }
        foreach (var length in new[] { 0, 7, 8, 67, 68, 84, original.Length - 1, original.Length + 1 })
        {
            var changed = new byte[length]; original.AsSpan(0, Math.Min(length, original.Length)).CopyTo(changed);
            File.WriteAllBytes(path, changed);
            await ThrowsAsync<Exception>(() => SecretVault.OpenAsync(path, Password));
            Assert(changed.SequenceEqual(File.ReadAllBytes(path)));
        }
        foreach (var offset in new[] { 12, 20 })
        {
            var changed = original.ToArray(); BinaryPrimitives.WriteUInt64LittleEndian(changed.AsSpan(offset), ulong.MaxValue);
            File.WriteAllBytes(path, changed);
            await ThrowsAsync<InvalidDataException>(() => SecretVault.OpenAsync(path, Password));
        }
        using (var stream = new FileStream(path, FileMode.Create)) stream.SetLength(Snapshot.MaximumPayload + Snapshot.HeaderLength + 18);
        await ThrowsAsync<InvalidDataException>(() => SecretVault.OpenAsync(path, Password));
        File.WriteAllBytes(path, original);
        using var valid = await SecretVault.OpenAsync(path, Password);
    }

    private static async Task MalformedPayload(string path)
    {
        var header = Snapshot.NewHeader();
        using var password = SecureBuffer.Copy(Password);
        using var key = Snapshot.Derive(password, header);
        foreach (var data in new[] { Array.Empty<byte>(), new byte[] { 129, 0, 0, 0 }, new byte[] { 1, 0, 0, 0 }, new byte[] { 0, 0, 0, 0, 1 } })
        {
            using var payload = SecureBuffer.Copy(data);
            File.WriteAllBytes(path, Snapshot.Encrypt(payload, key, header));
            await ThrowsAsync<InvalidDataException>(() => SecretVault.OpenAsync(path, Password));
        }
        var id = Guid.NewGuid();
        foreach (var data in new[]
        {
            Entries((Guid.Empty, (byte)1, new byte[1])),
            Entries((id, (byte)255, new byte[1])),
            Entries((id, (byte)1, Array.Empty<byte>())),
            Entries((id, (byte)2, new byte[31])),
            Entries((id, (byte)1, new byte[1]), (id, (byte)1, new byte[1])),
        })
        {
            using var payload = SecureBuffer.Copy(data);
            File.WriteAllBytes(path, Snapshot.Encrypt(payload, key, header));
            await ThrowsAsync<InvalidDataException>(() => SecretVault.OpenAsync(path, Password));
        }
        WriteNonfinalSnapshot(path, header, key);
        await ThrowsAsync<CryptographicException>(() => SecretVault.OpenAsync(path, Password));
    }

    private static byte[] Entries(params (Guid Id, byte Kind, byte[] Data)[] entries)
    {
        var result = new byte[4 + entries.Sum(x => 21 + x.Data.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(result, entries.Length);
        var offset = 4;
        foreach (var entry in entries)
        {
            entry.Id.TryWriteBytes(result.AsSpan(offset)); offset += 16;
            result[offset++] = entry.Kind;
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(offset), entry.Data.Length); offset += 4;
            entry.Data.CopyTo(result, offset); offset += entry.Data.Length;
        }
        return result;
    }

    private static unsafe void WriteNonfinalSnapshot(string path, byte[] header, SecureBuffer key)
    {
        var result = new byte[Snapshot.HeaderLength + 4 + 17]; header.CopyTo(result, 0);
        using var state = new SecureBuffer((int)Sodium.crypto_secretstream_xchacha20poly1305_statebytes());
        using var payload = new SecureBuffer(4);
        fixed (byte* p = result)
        {
            Sodium.Check(Sodium.crypto_secretstream_xchacha20poly1305_init_push(state.Pointer, p + 44, key.Pointer));
            Sodium.Check(Sodium.crypto_secretstream_xchacha20poly1305_push(state.Pointer, p + Snapshot.HeaderLength, null, payload.Pointer, 4, p, Snapshot.HeaderLength, 0));
        }
        File.WriteAllBytes(path, result);
    }

    private static async Task Concurrency(string path)
    {
        var vault = await SecretVault.CreateAsync(path, Password);
        var credential = vault.StoreCredential("borrowed"u8);
        vault.UseCredential(credential, secret =>
        {
            Throws<InvalidOperationException>(() => vault.Delete(credential));
            Throws<InvalidOperationException>(() => vault.CommitAsync());
            Assert(secret.SequenceEqual("borrowed"u8));
        });
        var signing = await vault.GenerateSigningKeyAsync();
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => vault.SignAsync(signing, new byte[] { 1 })));
        using var entered = new ManualResetEventSlim(); using var exit = new ManualResetEventSlim();
        var borrow = Task.Run(() => vault.UseCredential(credential, secret =>
        {
            entered.Set(); Assert(exit.Wait(TimeSpan.FromSeconds(10))); Assert(secret.SequenceEqual("borrowed"u8));
        }));
        Assert(entered.Wait(TimeSpan.FromSeconds(10)));
        var dispose = Task.Run(vault.Dispose);
        try
        {
            // The borrower holds the gate. Observe the disposal request before checking exclusion.
            Assert(SpinWait.SpinUntil(() => vault.IsClosing || dispose.IsCompleted, TimeSpan.FromSeconds(10)));
            Assert(vault.IsClosing && !dispose.IsCompleted);
        }
        finally { exit.Set(); }
        await Task.WhenAll(borrow, dispose);
        Throws<ObjectDisposedException>(() => vault.UseCredential(credential, _ => { }));
        vault.Dispose();
        using var again = await SecretVault.OpenAsync(path, Password);
        var handle = again.StoreCredential("active"u8);
        again.UseCredential(handle, secret => { again.Dispose(); Assert(secret.SequenceEqual("active"u8)); });
        Throws<ObjectDisposedException>(() => again.StoreCredential("rejected"u8));
    }

    private static async Task Atomicity(string path)
    {
        File.WriteAllBytes(path, "original"u8.ToArray());
        using var canceled = new CancellationTokenSource();
        Throws<OperationCanceledException>(() => AtomicFile.Write(path, "updated"u8, canceled.Token, canceled.Cancel));
        Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual("original"u8));
        Throws<IOException>(() => AtomicFile.Write(path, "updated"u8, default, () => throw new IOException("Synthetic write failure.")));
        Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual("original"u8));
        Assert(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp").Length == 0);
        Assert(await RunChild("--crash-before-replace", path) == 23);
        Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual("original"u8));
        Assert(await RunChild("--crash-after-replace", path) == 23);
        Assert(File.ReadAllBytes(path).AsSpan().SequenceEqual("updated"u8));
        var vaultPath = path + ".vault";
        using var vault = await SecretVault.CreateAsync(vaultPath, Password);
        var original = File.ReadAllBytes(vaultPath);
        vault.StoreCredential("uncommitted"u8);
        await ThrowsAsync<OperationCanceledException>(() => vault.CommitAsync(canceled.Token));
        Assert(original.SequenceEqual(File.ReadAllBytes(vaultPath)));
        await vault.CommitAsync();
        Assert(!original.SequenceEqual(File.ReadAllBytes(vaultPath)));
    }

    private static async Task WriterLock(string path)
    {
        using (var vault = await SecretVault.CreateAsync(path, Password)) Assert(await RunChild("--try-open", path) == 0);
        using var reopened = await SecretVault.OpenAsync(path, Password);
    }

    private static async Task InputBoundaries(string path)
    {
        Throws<ArgumentException>(() => SecretVault.CreateAsync(" ", Password));
        Throws<ArgumentOutOfRangeException>(() => SecretVault.CreateAsync(path, []));
        Throws<ArgumentOutOfRangeException>(() => SecretVault.CreateAsync(path, new byte[1025]));
        using var vault = await SecretVault.CreateAsync(path, Password);
        using var other = await SecretVault.CreateAsync(path + ".other", Password);
        var handle = vault.StoreCredential("value"u8);
        Throws<ArgumentException>(() => other.UseCredential(handle, _ => { }));
        Throws<ArgumentNullException>(() => vault.UseCredential(handle, null!));
        Throws<ArgumentOutOfRangeException>(() => vault.StoreCredential([]));
        Throws<ArgumentOutOfRangeException>(() => vault.StoreCredential(new byte[65537]));
        Throws<IOException>(() => vault.UseCredential(handle, _ => throw new IOException("Synthetic callback failure.")));
        vault.UseCredential(handle, secret => Assert(secret.SequenceEqual("value"u8)));
        var reachedMemoryLimit = false;
        for (var index = 1; index < 128; index++)
        {
            try { vault.StoreCredential("small"u8); }
            catch (CryptographicException)
            {
                // Strict locking may legitimately exhaust the host's locked-page allowance first.
                Assert(vault.GetCredentialIds().Count == index);
                reachedMemoryLimit = true;
                break;
            }
        }
        if (!reachedMemoryLimit)
        {
            Throws<InvalidOperationException>(() => vault.StoreCredential("full"u8));
            await ThrowsAsync<InvalidOperationException>(() => vault.GenerateSigningKeyAsync());
        }
        foreach (var id in vault.GetCredentialIds().Where(x => x != handle.Id)) vault.Delete(vault.GetCredential(id));
        vault.UseCredential(handle, secret => Assert(secret.SequenceEqual("value"u8)));
        var afterRelease = vault.StoreCredential("recovered"u8);
        vault.UseCredential(afterRelease, secret => Assert(secret.SequenceEqual("recovered"u8)));
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => SecretVault.OpenAsync(path + ".not-created", Password, canceled.Token));
        Assert(!File.Exists(path + ".not-created"));
        Assert(!File.Exists(path + ".not-created.lock"));
    }

    private static async Task<int> RunChild(string mode, string path)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (RuntimeFeature.IsDynamicCodeSupported)
        {
            // Managed runner may be hosted by either dotnet or its apphost.
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "NetWiv.Security.Vault.Tests.dll"));
        }
        start.ArgumentList.Add(mode); start.ArgumentList.Add(path);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(timeout.Token);
        return process.ExitCode;
    }

    private static async Task<int> Child(string[] args)
    {
        if (args[0] == "--try-open")
        {
            try { using var vault = await SecretVault.OpenAsync(args[1], Password); return 1; }
            catch (IOException) { return 0; }
        }
        if (args[0] == "--crash-before-replace")
            AtomicFile.Write(args[1], "updated"u8, default, () => Environment.Exit(23));
        if (args[0] == "--crash-after-replace")
        { AtomicFile.Write(args[1], "updated"u8, default); Environment.Exit(23); }
        return 2;
    }
}
