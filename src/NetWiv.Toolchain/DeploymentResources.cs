using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetWiv.Toolchain;

public sealed record DeploymentResourceEntry(string Path, string Sha256);
public sealed record DeploymentResourceManifest(int SchemaVersion, DeploymentResourceEntry[] Files);

[JsonSerializable(typeof(DeploymentResourceManifest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, WriteIndented = true)]
internal partial class DeploymentResourceJsonContext : JsonSerializerContext;

/// <summary>Stages only explicitly declared resources beneath the published resources directory.</summary>
public static class DeploymentResources
{
    private const string ManifestName = ".netwiv-resources.json";
    private const string NeutralManifest = ".app-resources.json";

    public static void Validate(string directory, string[] resources)
    {
        if (resources is null) throw new InvalidDataException("deployment.resources must be an array.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var key = PortablePath(resource);
            if (!paths.Add(key)) throw new InvalidDataException("Deployment resource paths must be unique without case distinctions.");
            var source = ApplicationIdentity.RequireFile(directory, resource);
            RejectLinks(source);
        }
    }

    public static void Stage(string directory, string[] resources, string publishDirectory) =>
        Stage(directory, resources, publishDirectory, false);

    internal static void Stage(string directory, string[] resources, string publishDirectory, bool whiteLabel)
    {
        Validate(directory, resources);
        var root = Path.Combine(Path.GetFullPath(publishDirectory), "resources");
        RejectLinks(root);
        if (resources.Length == 0 && !Directory.Exists(root)) return;
        var existing = Directory.Exists(root) ? AssetPipeline.Inspect(root).Assets.ToDictionary(entry => entry.Key, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, AssetEntry>(StringComparer.OrdinalIgnoreCase);
        var manifestName = whiteLabel ? NeutralManifest : ManifestName;
        var manifestPath = Path.Combine(root, manifestName);
        var previous = File.Exists(manifestPath)
            ? JsonSerializer.Deserialize(File.ReadAllText(manifestPath), DeploymentResourceJsonContext.Default.DeploymentResourceManifest)
                ?? throw new InvalidDataException("The deployment resource ownership manifest must be an object.")
            : new DeploymentResourceManifest(1, []);
        if (previous.SchemaVersion != 1 || previous.Files is null) throw new InvalidDataException("Unsupported deployment resource ownership manifest.");
        var owned = new Dictionary<string, DeploymentResourceEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in previous.Files)
        {
            if (entry is null || string.Equals(entry.Path, manifestName, StringComparison.OrdinalIgnoreCase) || !string.Equals(entry.Path, PortablePath(entry.Path), StringComparison.Ordinal) || !owned.TryAdd(entry.Path, entry) || entry.Sha256 is null || entry.Sha256.Length != 64 || entry.Sha256.Any(c => !char.IsAsciiHexDigit(c)))
                throw new InvalidDataException("Invalid deployment resource ownership manifest.");
            if (existing.TryGetValue(entry.Path, out var file) && (!string.Equals(file.Key, entry.Path, StringComparison.Ordinal) || !string.Equals(file.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("A previously staged resource was modified outside the build; choose a clean publish directory.");
        }
        var current = resources.Select(resource => new DeploymentResourceEntry(PortablePath(resource), Hash(ApplicationIdentity.RequireFile(directory, resource))))
            .OrderBy(entry => entry.Path, StringComparer.Ordinal).ToArray();
        foreach (var entry in current)
        {
            if (entry.Path.Equals(manifestName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A deployment resource collides with the resource ownership manifest.");
            if (existing.TryGetValue(entry.Path, out var file) && (!owned.ContainsKey(entry.Path) || !string.Equals(file.Key, entry.Path, StringComparison.Ordinal)))
                throw new IOException("A deployment resource collides with an existing unowned file; choose a clean publish directory.");
            var target = DesktopConfiguration.ResolveChild(root, entry.Path);
            if (Directory.Exists(target)) throw new IOException("A deployment resource collides with an output directory.");
            for (var parent = Path.GetDirectoryName(target); parent is not null && parent != root; parent = Path.GetDirectoryName(parent))
                if (File.Exists(parent)) throw new IOException("A deployment resource parent collides with an output file.");
        }
        foreach (var entry in previous.Files)
            if (Directory.Exists(DesktopConfiguration.ResolveChild(root, entry.Path))) throw new IOException("A previously staged resource was replaced by an output directory.");
        var temporary = Path.Combine(Path.GetFullPath(publishDirectory), ".netwiv-resource-staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        var changed = new List<string>();
        var backups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retainTemporary = false;
        try
        {
            // Snapshot and verify every source before changing any published file.
            foreach (var entry in current)
            {
                var staged = DesktopConfiguration.ResolveChild(temporary, "current/" + entry.Path);
                CopyFile(DesktopConfiguration.ResolveChild(directory, entry.Path), staged);
                if (Hash(staged) != entry.Sha256) throw new IOException("A deployment resource changed while staging; run the build again.");
            }
            foreach (var entry in previous.Files.Where(entry => existing.ContainsKey(entry.Path)))
            {
                var backup = DesktopConfiguration.ResolveChild(temporary, "previous/" + entry.Path);
                CopyFile(DesktopConfiguration.ResolveChild(root, entry.Path), backup);
                if (!string.Equals(Hash(backup), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("A previously staged resource changed during the build; no output was replaced.");
                backups.Add(entry.Path);
            }
            var nextManifest = Path.Combine(temporary, manifestName);
            File.WriteAllText(nextManifest, JsonSerializer.Serialize(new DeploymentResourceManifest(1, current), DeploymentResourceJsonContext.Default.DeploymentResourceManifest) + "\n");
            foreach (var entry in current)
                Directory.CreateDirectory(Path.GetDirectoryName(DesktopConfiguration.ResolveChild(root, entry.Path))!);
            Directory.CreateDirectory(root);
            try
            {
                foreach (var entry in current)
                {
                    File.Move(DesktopConfiguration.ResolveChild(temporary, "current/" + entry.Path), DesktopConfiguration.ResolveChild(root, entry.Path), overwrite: backups.Contains(entry.Path));
                    changed.Add(entry.Path);
                }
                var paths = current.Select(entry => entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in previous.Files.Where(entry => !paths.Contains(entry.Path) && backups.Contains(entry.Path)))
                {
                    File.Delete(DesktopConfiguration.ResolveChild(root, entry.Path));
                    changed.Add(entry.Path);
                }
                File.Move(nextManifest, manifestPath, overwrite: true);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                try
                {
                    foreach (var path in changed.AsEnumerable().Reverse())
                        if (backups.Contains(path)) File.Move(DesktopConfiguration.ResolveChild(temporary, "previous/" + path), DesktopConfiguration.ResolveChild(root, path), overwrite: true);
                        else File.Delete(DesktopConfiguration.ResolveChild(root, path));
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
                {
                    retainTemporary = true;
                    throw new IOException("Resource rollback failed; recover the preserved files from " + temporary + ".", new AggregateException(failure, rollback));
                }
                throw;
            }
        }
        finally { if (!retainTemporary) Directory.Delete(temporary, recursive: true); }
    }

    private static void CopyFile(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(source));
    }

    private static string PortablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || !OperatingSystem.IsWindows() && path.Contains('\\'))
            throw new InvalidDataException("Deployment resources must use portable relative file paths.");
        var key = path.Replace('\\', '/');
        if (key.Equals(ManifestName, StringComparison.OrdinalIgnoreCase) || key.Split('/').Any(part => part is "" or "." or ".." ||
            part.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c)) || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("Deployment resources must use portable relative file paths.");
        return key;
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Deployment resources cannot traverse symbolic links or reparse points.");
    }
}
