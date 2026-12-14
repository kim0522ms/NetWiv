using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;

namespace NetWiv.Desktop.Assets;

public sealed partial class AssetBundle
{
    internal const string ResourceName = "application.assets";
    internal static ReadOnlySpan<byte> Header => "ApplicationAssets\0\x01"u8;
    private const int KeyBytes = 32;

    /// <summary>Use packaged assets when embedded, otherwise load the normal wwwroot directory.</summary>
    public static AssetBundle FromApplication(Assembly application, string resourceDirectory, AssetBundleOptions? options = null)
    {
        using var stream = application.GetManifestResourceStream(ResourceName);
        if (stream is null) return FromDirectory(Path.Combine(resourceDirectory, "wwwroot"), options);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return OpenApplication(bytes, options, exact: true);
    }

    internal static void WriteApplication(Stream output, IEnumerable<AssetFile> files)
    {
        var key = RandomNumberGenerator.GetBytes(KeyBytes);
        using var buffer = new MemoryStream();
        ProtectedAssetBundle.Write(buffer, files, key);
        output.Write(Header);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(size, checked((int)buffer.Length));
        output.Write(size);
        output.Write(key);
        buffer.WriteTo(output);
    }

    internal static AssetBundle OpenApplication(ReadOnlyMemory<byte> data, AssetBundleOptions? options = null, bool exact = false)
    {
        var begin = Header.Length + 4 + KeyBytes;
        if (data.Length < begin || !data.Span.StartsWith(Header)) throw new InvalidDataException("Invalid asset resource.");
        int size = BinaryPrimitives.ReadInt32LittleEndian(data.Span[Header.Length..]);
        if (size <= 0 || size > data.Length - begin || exact && size != data.Length - begin) throw new InvalidDataException("Invalid asset resource length.");
        return FromProtectedBundle(data.Slice(begin, size), data.Span.Slice(begin - KeyBytes, KeyBytes), options);
    }
}
