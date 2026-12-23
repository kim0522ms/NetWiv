using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace NetWiv.Desktop;

/// <summary>A signed feed describes one application, platform and installer.</summary>
public sealed record UpdateRelease(string ApplicationId, string Rid, Version Version, Uri Url, long Size, string Sha256)
{
    internal static string HostRid => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
        Architecture.X64 when OperatingSystem.IsLinux() => "linux-x64",
        Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
        Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
        _ => throw new PlatformNotSupportedException()
    };

    internal string Extension => Path.GetExtension(Url.AbsolutePath).ToLowerInvariant();

    private void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ApplicationId);
        if (!Url.IsAbsoluteUri || Url.Scheme != Uri.UriSchemeHttps || Url.UserInfo.Length != 0 ||
            Url.Fragment.Length != 0 || Size <= 0 || Sha256.Length != 64 || !Sha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid HTTPS installer URL, length or SHA-256.");
        if ((Rid, Extension) is not (("win-x64", ".exe" or ".msi") or ("linux-x64" or "linux-arm64", ".deb" or ".rpm" or ".appimage")
            or ("osx-arm64", ".dmg")))
            throw new InvalidDataException("Unsupported update installer for this platform.");
    }

    /// <summary>Creates the feed using a release-only ECDSA P-256 private key.</summary>
    public byte[] Sign(ECDsa key)
    {
        Validate();
        if (key.KeySize != 256) throw new ArgumentException("Expected a P-256 signing key.", nameof(key));
        using var payload = new MemoryStream();
        using (var writer = new Utf8JsonWriter(payload))
        {
            writer.WriteStartObject();
            writer.WriteString("app", ApplicationId);
            writer.WriteString("rid", Rid);
            writer.WriteString("version", Version.ToString());
            writer.WriteString("url", Url.AbsoluteUri);
            writer.WriteNumber("size", Size);
            writer.WriteString("sha256", Sha256);
            writer.WriteEndObject();
        }
        var bytes = payload.ToArray();
        using var feed = new MemoryStream();
        using (var writer = new Utf8JsonWriter(feed))
        {
            writer.WriteStartObject();
            writer.WriteBase64String("payload", bytes);
            writer.WriteBase64String("signature", key.SignData(bytes, HashAlgorithmName.SHA256));
            writer.WriteEndObject();
        }
        return feed.ToArray();
    }

    internal static UpdateRelease Verify(byte[] feed, string publicKey, string applicationId)
    {
        using var envelope = JsonDocument.Parse(feed);
        var bytes = envelope.RootElement.GetProperty("payload").GetBytesFromBase64();
        var signature = envelope.RootElement.GetProperty("signature").GetBytesFromBase64();
        using var key = ECDsa.Create();
        key.ImportFromPem(publicKey);
        if (key.KeySize != 256 || !key.VerifyData(bytes, signature, HashAlgorithmName.SHA256))
            throw new CryptographicException("Update feed signature verification failed.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        string Read(string name) => root.GetProperty(name).GetString() ?? throw new InvalidDataException(name);
        var release = new UpdateRelease(Read("app"), Read("rid"), Version.Parse(Read("version")),
            new Uri(Read("url"), UriKind.Absolute), root.GetProperty("size").GetInt64(), Read("sha256"));
        release.Validate();
        if (release.ApplicationId != applicationId || release.Rid != HostRid)
            throw new InvalidDataException("Update targets a different application or platform.");
        return release;
    }
}
