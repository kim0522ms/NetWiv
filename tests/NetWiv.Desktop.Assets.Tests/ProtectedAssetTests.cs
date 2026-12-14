using System.Security.Cryptography;
using System.Text;
using NetWiv.Desktop;
using NetWiv.Desktop.Assets;

internal static class ProtectedAssetTests
{
    public static async Task Run()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var content = Encoding.UTF8.GetBytes(new string('x', 65536) + "끝");
        AssetFile[] files = [new("index.html", "hello"u8.ToArray()), new("nested/한글.js", content),
            new("empty", Array.Empty<byte>(), "application/example"), new("random", RandomNumberGenerator.GetBytes(257))];
        var bytes = Pack(files, key);
        if (bytes.Length >= content.Length || bytes.AsSpan().IndexOf("index.html"u8) >= 0 ||
            bytes.AsSpan().IndexOf("hello"u8) >= 0 || bytes.SequenceEqual(Pack(files, key)))
            throw new Exception("Expected compressed, randomized protection of paths and content.");

        Throws<ArgumentException>(() => Pack(files, new byte[16]));
        Throws<ArgumentException>(() => AssetBundle.FromProtectedBundle(bytes, new byte[16]));
        Throws<CryptographicException>(() => AssetBundle.FromProtectedBundle(bytes, new byte[32]));
        Throws<InvalidDataException>(() => AssetBundle.FromProtectedBundle(bytes.AsMemory(0, 4), key));
        Throws<InvalidDataException>(() => AssetBundle.FromProtectedBundle(bytes.AsMemory(0, bytes.Length - 1), key));
        foreach (int offset in new[] { 6, 35, bytes.Length - 5 })
        {
            var changed = bytes.ToArray();
            changed[offset] ^= 1;
            Throws<CryptographicException>(() => AssetBundle.FromProtectedBundle(changed, key));
        }
        foreach (var options in new AssetBundleOptions[] { new() { MaximumFileCount = 1 },
            new() { MaximumFileBytes = 64 }, new() { MaximumTotalBytes = content.Length } })
        {
            Throws<InvalidDataException>(() => Pack(files, key, options));
            Throws<InvalidDataException>(() => AssetBundle.FromProtectedBundle(bytes, key, options));
        }
        Throws<ArgumentException>(() => Pack([new("../bad", content)], key));
        Throws<ArgumentException>(() => Pack([new("bad", content, "text/plain\r\nX: 1")], key));
        Throws<InvalidDataException>(() => Pack([files[0], files[0]], key));
        if (AssetBundle.FromProtectedBundle(Pack([], key), key).Count != 0) throw new Exception("Empty bundle.");

        var bundle = AssetBundle.FromProtectedBundle(bytes, key);
        if (bundle.Count != files.Length) throw new Exception("Protected asset count.");
        Array.Clear(bytes);
        Array.Clear(key);
        var plain = AssetBundle.FromFiles(files);
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            (await bundle.HandleAsync(new(new("netwiv://app/nested/한글.js"), "GET", [], default))).Body)));
        if (reads.Any(body => !body.Equals(reads[0])) || !reads[0].Span.SequenceEqual(content))
            throw new Exception("Concurrent reads must share one immutable asset.");

        await Compare("https://netwiv.localhost/");
        await Compare("netwiv://app/empty");
        await Compare("netwiv://app/random");
        await Compare("netwiv://app/nested/%ED%95%9C%EA%B8%80.js", "HEAD");
        await Compare("netwiv://app/index.html", range: "bytes=1-3");
        await Compare("netwiv://app/index.html", range: "bytes=9-");
        await Compare("netwiv://app/missing");
        await Compare("https://example.invalid/index.html");
        await Compare("netwiv://app/index.html", "POST");
        Console.WriteLine("PASS protected asset integrity, budgets, snapshots, concurrent serving and response parity");

        async Task Compare(string uri, string method = "GET", string? range = null)
        {
            ResourceRequest request = new(new(uri), method, range is null ? [] : [new("Range", range)], default);
            var expected = await plain.HandleAsync(request);
            var actual = await bundle.HandleAsync(request);
            if (actual.Status != expected.Status || actual.ContentType != expected.ContentType ||
                !actual.Body.Span.SequenceEqual(expected.Body.Span) ||
                !(actual.Headers ?? []).SequenceEqual(expected.Headers ?? []))
                throw new Exception($"Protected response mismatch for {method} {uri} {range}.");
        }
    }

    private static byte[] Pack(AssetFile[] files, byte[] key, AssetBundleOptions? options = null)
    {
        using var stream = new MemoryStream();
        ProtectedAssetBundle.Write(stream, files, key, options);
        return stream.ToArray();
    }

    private static void Throws<T>(Action run) where T : Exception
    {
        try { run(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }
}
