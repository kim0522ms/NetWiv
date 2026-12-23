using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Toolchain;

public sealed record DeploymentPayloadManifest(int SchemaVersion, string RuntimeIdentifier, string Backend)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IpcFingerprint { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssetDigest { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProtectedAssets { get; init; }
}

[JsonSerializable(typeof(DeploymentPayloadManifest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, WriteIndented = true)]
internal partial class DeploymentPayloadJsonContext : JsonSerializerContext;

/// <summary>Identifies a published payload without inspecting or loading application assemblies.</summary>
public static class DeploymentPayload
{
    public const string ManifestFileName = "netwiv.deployment.json";

    private const string NeutralManifest = "app.deployment.json";
    private const string NeutralAppleLibrary = "libdesktop-apple.dylib";

    public static void Write(string directory, string runtimeIdentifier, string backend) =>
        Write(directory, runtimeIdentifier, backend, false);

    public static void Write(string directory, string runtimeIdentifier, string backend, bool whiteLabel) =>
        Write(directory, runtimeIdentifier, backend, whiteLabel, null, false);

    internal static void Write(string directory, string runtimeIdentifier, string backend, bool whiteLabel, string? fingerprint, bool protect)
    {
        if (whiteLabel) CheckNames(directory);
        var manifest = new DeploymentPayloadManifest(1, runtimeIdentifier, backend)
        {
            IpcFingerprint = fingerprint, ProtectedAssets = protect,
            AssetDigest = fingerprint is null || protect ? null : IpcAudit.Digest(Path.Combine(directory, "wwwroot"))
        };
        ValidateIdentity(manifest, runtimeIdentifier);
        ValidateNativeAssets(directory, manifest, whiteLabel);
        var path = Path.Combine(Path.GetFullPath(directory), whiteLabel ? NeutralManifest : ManifestFileName);
        RejectLinks(path);
        if (File.Exists(path)) Read(directory, whiteLabel); // The filename is reserved; never truncate unrelated output.
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, DeploymentPayloadJsonContext.Default.DeploymentPayloadManifest) + "\n");
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static DeploymentPayloadManifest Validate(string directory, string runtimeIdentifier) =>
        Validate(directory, runtimeIdentifier, false);

    public static DeploymentPayloadManifest Validate(string directory, string runtimeIdentifier, bool whiteLabel)
    {
        if (whiteLabel) CheckNames(directory);
        var manifest = Read(directory, whiteLabel);
        ValidateIdentity(manifest, runtimeIdentifier);
        ValidateNativeAssets(directory, manifest, whiteLabel);
        if (manifest.AssetDigest != null && manifest.AssetDigest != IpcAudit.Digest(Path.Combine(directory, "wwwroot")))
            throw new InvalidDataException("Published IPC assets have changed.");
        return manifest;
    }

    internal static void CheckNames(string directory)
    {
        RejectLinks(Path.GetFullPath(directory));
        var entries = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", entries))
        {
            if (Path.GetFileName(entry).Contains("netwiv", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"deployment.whiteLabel cannot publish '{Path.GetRelativePath(directory, entry)}'. Rename the input or choose a clean output directory.");
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("White-label output cannot contain symbolic links or reparse points.");
        }
    }

    private static DeploymentPayloadManifest Read(string directory, bool whiteLabel)
    {
        var filename = whiteLabel ? NeutralManifest : ManifestFileName;
        var path = Path.Combine(Path.GetFullPath(directory), filename);
        RejectLinks(path);
        if (!File.Exists(path)) throw new InvalidDataException("Published payload requires " + filename + ". Publish with NetWiv.Desktop.Sdk or declare the payload with DeploymentPayload.Write before bundling.");
        if (new FileInfo(path).Length > 4096) throw new InvalidDataException(filename + " is a reserved, bounded deployment manifest.");
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(path), DeploymentPayloadJsonContext.Default.DeploymentPayloadManifest)
            ?? throw new InvalidDataException("The deployment manifest must be an object.");
        ValidateIdentity(manifest, manifest.RuntimeIdentifier);
        return manifest;
    }

    private static void ValidateIdentity(DeploymentPayloadManifest manifest, string runtimeIdentifier)
    {
        if (manifest.SchemaVersion != 1 || runtimeIdentifier is not ("win-x64" or "linux-x64" or "linux-arm64" or "osx-arm64") || manifest.RuntimeIdentifier != runtimeIdentifier)
            throw new InvalidDataException("The published deployment manifest must use schemaVersion 1 and match the selected desktop RID.");
        var expected = runtimeIdentifier switch { "win-x64" => "windows", "linux-x64" or "linux-arm64" => "linux", _ => "macos" };
        if (manifest.Backend != "none" && manifest.Backend != expected)
            throw new InvalidDataException("The published deployment backend does not match the selected desktop RID.");
    }

    private static void ValidateNativeAssets(string directory, DeploymentPayloadManifest manifest, bool whiteLabel)
    {
        if (manifest.Backend != "macos") return;
        var filename = whiteLabel ? NeutralAppleLibrary : "libnetwiv-apple.dylib";
        var library = Path.Combine(Path.GetFullPath(directory), filename);
        RejectLinks(library);
        if (!File.Exists(library)) throw new InvalidDataException($"The macOS desktop payload requires {filename}. Build or restore the arm64 Apple shim before publishing.");
        using var input = File.OpenRead(library);
        Span<byte> header = stackalloc byte[32];
        if (input.Read(header) != header.Length || BinaryPrimitives.ReadUInt32LittleEndian(header) != 0xfeedfacf ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 0x0100000c || BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != 6)
            throw new InvalidDataException($"{filename} must be a thin arm64 Mach-O dynamic library. Header validation does not verify the runtime ABI or code signature.");
    }

    private static void RejectLinks(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Deployment metadata and native assets cannot traverse symbolic links or reparse points.");
    }
}
