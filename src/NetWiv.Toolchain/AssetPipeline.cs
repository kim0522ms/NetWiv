using System.Security.Cryptography;
using System.Text.Json;

namespace NetWiv.Toolchain;

public sealed record AssetEntry(string Key, string Sha256, long Length, string ContentType);
public sealed record AssetManifest(int SchemaVersion, AssetEntry[] Assets);

public static class AssetPipeline
{
    public static AssetManifest Inspect(string directory)
    {
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The application asset directory does not exist.");
        ValidateAncestors(root);
        var entries = new List<AssetEntry>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Visit(root);
        return new(1, entries.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToArray());

        void Visit(string current)
        {
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Asset symbolic links and reparse points are not supported.");
            var directoryKey = Path.GetRelativePath(root, current);
            if (directories.TryGetValue(directoryKey, out var spelling) && spelling != directoryKey)
                throw new InvalidDataException("Asset directory names must use consistent casing.");
            directories[directoryKey] = directoryKey;
            foreach (var child in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(child);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Asset symbolic links and reparse points are not supported.");
                if ((attributes & FileAttributes.Directory) != 0) { Visit(child); continue; }
                var relative = Path.GetRelativePath(root, child);
                if (Path.DirectorySeparatorChar != '\\' && relative.Contains('\\'))
                    throw new InvalidDataException("Asset filenames cannot contain backslashes.");
                var key = relative.Replace('\\', '/');
                if (!keys.Add(key)) throw new InvalidDataException("Asset names must be unique without case distinctions.");
                ResolveAsset(root, key);
                using var stream = File.OpenRead(child);
                entries.Add(new(key, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(), stream.Length, Mime(key)));
            }
        }
    }

    public static void Stage(string source, string destination) => Stage(source, destination, false);

    internal static void Stage(string source, string destination, bool whiteLabel,
        string? scopedCssBundle = null, string? scopedCssName = null, bool ipc = false, bool embedded = false)
    {
        var manifest = Inspect(source);
        Dictionary<string, string>? sourceKeys = null;
        if (whiteLabel)
        {
            sourceKeys = new(StringComparer.OrdinalIgnoreCase);
            var mapped = new List<AssetEntry>();
            foreach (var asset in manifest.Assets)
            {
                var key = asset.Key;
                if (key == "netwiv-desktop.js" || key.StartsWith("netwiv-desktop/", StringComparison.Ordinal))
                    // Only loose files pass through the directory loader's URL mapping.
                    key = (embedded ? "appweb-desktop" : "_desktop-bridge") + key["netwiv-desktop".Length..];
                else if (key.Equals("_desktop-bridge.js", StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith("_desktop-bridge/", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("_desktop-bridge", StringComparison.OrdinalIgnoreCase) ||
                         key.Equals("appweb-desktop.js", StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith("appweb-desktop/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Reserved white-label frontend path '{key}'.");
                if (key.Contains("netwiv", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Rename frontend asset '{key}' before white-label publishing.");
                sourceKeys.Add(key, asset.Key);
                mapped.Add(asset with { Key = key });
            }
            manifest = new(1, mapped.OrderBy(asset => asset.Key, StringComparer.Ordinal).ToArray());
        }
        if (!string.IsNullOrEmpty(scopedCssBundle))
        {
            if (string.IsNullOrEmpty(scopedCssName) || scopedCssName.Contains('/') ||
                !scopedCssName.EndsWith(".styles.css", StringComparison.Ordinal) ||
                manifest.Assets.Any(a => a.Key.Equals(scopedCssName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The scoped CSS bundle needs a unique .styles.css filename.");
            ResolveAsset(Path.GetFullPath(source), scopedCssName);
            if (whiteLabel && scopedCssName.Contains("netwiv", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Rename the application assembly before white-label publishing.");
            scopedCssBundle = Path.GetFullPath(scopedCssBundle);
            ValidateAncestors(Path.GetDirectoryName(scopedCssBundle)!);
            if ((File.GetAttributes(scopedCssBundle) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The scoped CSS bundle cannot be a symbolic link.");
            using var css = File.OpenRead(scopedCssBundle);
            var entry = new AssetEntry(scopedCssName, Convert.ToHexString(SHA256.HashData(css)).ToLowerInvariant(), css.Length, Mime(scopedCssName));
            manifest = new(1, manifest.Assets.Append(entry).OrderBy(a => a.Key, StringComparer.Ordinal).ToArray());
        }
        var sourceRoot = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar);
        var targetRoot = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar);
        if (sourceRoot.Equals(targetRoot, StringComparison.OrdinalIgnoreCase) ||
            targetRoot.StartsWith(sourceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            sourceRoot.StartsWith(targetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Asset source and output directories must not overlap.");
        ValidateAncestors(targetRoot);
        var manifestPath = DesktopConfiguration.ResolveChild(Path.GetDirectoryName(targetRoot)!, whiteLabel ? "app.assets.json" : "netwiv.assets.json");
        if (whiteLabel && File.Exists(manifestPath))
        {
            var previousManifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), ConfigurationJsonContext.Default.AssetManifest);
            if (previousManifest is not { SchemaVersion: 1, Assets: not null })
                throw new InvalidDataException("app.assets.json is reserved. Choose a clean publish directory.");
        }
        Directory.CreateDirectory(targetRoot);
        // Inspect the destination too, so no existing link can redirect a copy or cleanup.
        var previous = Inspect(targetRoot);
        // Remove old spellings before copying: on case-insensitive filesystems a later
        // stale deletion would otherwise delete the replacement that shares its path.
        var current = manifest.Assets.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in previous.Assets)
        {
            if (current.Contains(entry.Key)) continue;
            var stale = ResolveAsset(targetRoot, entry.Key);
            File.Delete(stale);
            for (var parent = Path.GetDirectoryName(stale); parent != targetRoot && parent is not null &&
                Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any(); parent = Path.GetDirectoryName(parent))
                Directory.Delete(parent);
        }
        foreach (var entry in manifest.Assets)
        {
            var target = ResolveAsset(targetRoot, entry.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var input = !string.IsNullOrEmpty(scopedCssBundle) && entry.Key == scopedCssName
                ? scopedCssBundle : ResolveAsset(sourceRoot, sourceKeys?[entry.Key] ?? entry.Key);
            File.Copy(input, target, overwrite: true);
            using (var copied = File.OpenRead(target))
                if (!Convert.ToHexString(SHA256.HashData(copied)).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("An asset changed while staging. Run the build again.");
            if (whiteLabel && Path.GetExtension(target).ToLowerInvariant() is ".js" or ".mjs" or ".html" or ".cjs")
            {
                var text = File.ReadAllText(target, new System.Text.UTF8Encoding(false, true));
                var rewritten = WhiteLabel.Frontend(text);
                if (text != rewritten) File.WriteAllText(target, rewritten);
            }
        }
        // An existing nonempty parent may prevent a case-only directory rename. Keep
        // its contents and reject the mismatched physical spelling instead of publishing it.
        var staged = Inspect(targetRoot);
        if (whiteLabel && ipc)
        {
            var stamp = Path.Combine(targetRoot, "ipc.fingerprint");
            using var original = JsonDocument.Parse(File.ReadAllBytes(stamp));
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("fingerprint", original.RootElement.GetProperty("fingerprint").GetString());
                writer.WriteStartObject("files");
                foreach (var asset in staged.Assets)
                    if (sourceKeys!.TryGetValue(asset.Key, out var sourceKey) && original.RootElement.GetProperty("files").TryGetProperty(sourceKey, out _))
                        writer.WriteString(asset.Key, asset.Sha256);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            File.WriteAllBytes(stamp, buffer.ToArray());
            staged = Inspect(targetRoot);
        }
        if (!staged.Assets.Select(entry => entry.Key).SequenceEqual(manifest.Assets.Select(entry => entry.Key), StringComparer.Ordinal))
            throw new InvalidDataException("Asset output path casing does not match the source. Choose an empty dedicated asset output directory.");
        File.WriteAllText(manifestPath,
            JsonSerializer.Serialize(staged, ConfigurationJsonContext.Default.AssetManifest) + "\n");
    }

    private static string ResolveAsset(string root, string key)
    {
        if (Path.IsPathRooted(key) || key.Split('/').Any(part => part is "" or "." or ".." ||
            part.Contains(':') || part.Contains('\\') || part.EndsWith('.') || part.EndsWith(' ')))
            throw new InvalidDataException("Asset names must be portable relative paths.");
        var full = Path.GetFullPath(Path.Combine(root, key.Replace('/', Path.DirectorySeparatorChar)));
        var relative = Path.GetRelativePath(root, full);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new InvalidDataException("Asset paths must remain inside the asset directory.");
        return full;
    }

    private static void ValidateAncestors(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Asset directory ancestors cannot be symbolic links or reparse points.");
    }

    private static string Mime(string key) => Path.GetExtension(key).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8", ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8", ".json" => "application/json", ".svg" => "image/svg+xml",
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
        ".woff2" => "font/woff2", ".wasm" => "application/wasm", _ => "application/octet-stream"
    };
}
