using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Toolchain;

public sealed record DeploymentPayloadManifest(int SchemaVersion, string RuntimeIdentifier, string Backend);

[JsonSerializable(typeof(DeploymentPayloadManifest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, WriteIndented = true)]
internal partial class DeploymentPayloadJsonContext : JsonSerializerContext;

/// <summary>Identifies a published payload without inspecting or loading application assemblies.</summary>
public static class DeploymentPayload
{
    public const string ManifestFileName = "netwiv.deployment.json";

    public static void Write(string directory, string runtimeIdentifier, string backend)
    {
        var manifest = new DeploymentPayloadManifest(1, runtimeIdentifier, backend);
        ValidateIdentity(manifest, runtimeIdentifier);
        ValidateNativeAssets(directory, manifest);
        var path = Path.Combine(Path.GetFullPath(directory), ManifestFileName);
        RejectLinks(path);
        if (File.Exists(path)) Read(directory); // The filename is reserved; never truncate unrelated output.
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, DeploymentPayloadJsonContext.Default.DeploymentPayloadManifest) + "\n");
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static DeploymentPayloadManifest Validate(string directory, string runtimeIdentifier)
    {
        var manifest = Read(directory);
        ValidateIdentity(manifest, runtimeIdentifier);
        ValidateNativeAssets(directory, manifest);
        return manifest;
    }

    private static DeploymentPayloadManifest Read(string directory)
    {
        var path = Path.Combine(Path.GetFullPath(directory), ManifestFileName);
        RejectLinks(path);
        if (!File.Exists(path)) throw new InvalidDataException("Published payload requires " + ManifestFileName + ". Publish with NetWiv.Desktop.Sdk or declare the payload with DeploymentPayload.Write before bundling.");
        if (new FileInfo(path).Length > 4096) throw new InvalidDataException(ManifestFileName + " is a reserved, bounded deployment manifest.");
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(path), DeploymentPayloadJsonContext.Default.DeploymentPayloadManifest)
            ?? throw new InvalidDataException("The deployment manifest must be an object.");
        ValidateIdentity(manifest, manifest.RuntimeIdentifier);
        return manifest;
    }

    private static void ValidateIdentity(DeploymentPayloadManifest manifest, string runtimeIdentifier)
    {
        if (manifest.SchemaVersion != 1 || runtimeIdentifier is not ("win-x64" or "linux-x64" or "osx-arm64") || manifest.RuntimeIdentifier != runtimeIdentifier)
            throw new InvalidDataException("The published deployment manifest must use schemaVersion 1 and match the selected desktop RID.");
        var expected = runtimeIdentifier switch { "win-x64" => "windows", "linux-x64" => "linux", _ => "macos" };
        if (manifest.Backend != "none" && manifest.Backend != expected)
            throw new InvalidDataException("The published deployment backend does not match the selected desktop RID.");
    }

    private static void ValidateNativeAssets(string directory, DeploymentPayloadManifest manifest)
    {
        if (manifest.Backend != "macos") return;
        var library = Path.Combine(Path.GetFullPath(directory), "libnetwiv-apple.dylib");
        RejectLinks(library);
        if (!File.Exists(library)) throw new InvalidDataException("The macOS desktop payload requires libnetwiv-apple.dylib. Build or restore the arm64 Apple shim before publishing.");
        using var input = File.OpenRead(library);
        Span<byte> header = stackalloc byte[32];
        if (input.Read(header) != header.Length || BinaryPrimitives.ReadUInt32LittleEndian(header) != 0xfeedfacf ||
            BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 0x0100000c || BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) != 6)
            throw new InvalidDataException("libnetwiv-apple.dylib must be a thin arm64 Mach-O dynamic library. Header validation does not verify the runtime ABI or code signature.");
    }

    private static void RejectLinks(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Deployment metadata and native assets cannot traverse symbolic links or reparse points.");
    }
}
