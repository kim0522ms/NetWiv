using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace NetWiv.Desktop.Assets;

public sealed record AssetFile(string Path, ReadOnlyMemory<byte> Content, string? ContentType = null);

public sealed record AssetBundleOptions
{
    public int MaximumFileCount { get; init; } = 4096;
    public int MaximumFileBytes { get; init; } = 16 * 1024 * 1024;
    public long MaximumTotalBytes { get; init; } = 64 * 1024 * 1024;
    public string ContentSecurityPolicy { get; init; } = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
}

/// <summary>Serves bounded snapshots of trusted application build output.</summary>
/// <remarks>Directory loading is for trusted build output, not an adversarial writable filesystem.
/// No filesystem access occurs while handling browser requests.</remarks>
public sealed partial class AssetBundle : IDevelopmentAssets
{
    private volatile FrozenDictionary<string, AssetFile> _files;
    private readonly KeyValuePair<string, string>[] _headers;

    private AssetBundle(Dictionary<string, AssetFile> files, AssetBundleOptions options)
    {
        _files = files.ToFrozenDictionary(StringComparer.Ordinal);
        _headers =
        [
            new("Cache-Control", "no-store"),
            new("Accept-Ranges", "bytes"),
            new("X-Content-Type-Options", "nosniff"),
            new("Content-Security-Policy", options.ContentSecurityPolicy)
        ];
    }

    private readonly FrozenDictionary<string, Lazy<AssetFile>>? _protectedFiles;

    private AssetBundle(FrozenDictionary<string, Lazy<AssetFile>> files, AssetBundleOptions options)
        : this(new Dictionary<string, AssetFile>(StringComparer.Ordinal), options) => _protectedFiles = files;

    internal IEnumerable<AssetFile> ReadProtectedFiles()
    {
        if (_protectedFiles is null) throw new InvalidOperationException("Expected a protected asset bundle.");
        foreach (var file in _protectedFiles.Values) yield return file.Value;
    }

    public int Count => _protectedFiles?.Count ?? _files.Count;

    /// <summary>Authenticates a protected snapshot and materializes each asset on its first request.</summary>
    public static AssetBundle FromProtectedBundle(ReadOnlyMemory<byte> bundle, ReadOnlySpan<byte> key,
        AssetBundleOptions? options = null)
    {
        options ??= new();
        Validate(options);
        return new(ProtectedAssetBundle.Open(bundle, key, options), options);
    }

    public static AssetBundle FromFiles(IEnumerable<AssetFile> files, AssetBundleOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        options ??= new();
        Validate(options);
        var entries = new Dictionary<string, AssetFile>(StringComparer.Ordinal);
        long total = 0;
        foreach (AssetFile file in files)
        {
            ArgumentNullException.ThrowIfNull(file);
            ValidatePath(file.Path);
            if (entries.Count >= options.MaximumFileCount || file.Content.Length > options.MaximumFileBytes ||
                file.Content.Length > options.MaximumTotalBytes - total)
                throw new InvalidDataException("The asset bundle exceeds its configured limits.");
            string contentType = file.ContentType ?? Mime(file.Path);
            ValidateHeader(contentType);
            if (!entries.TryAdd(file.Path, new(file.Path, file.Content.ToArray(), contentType)))
                throw new InvalidDataException("Duplicate asset path.");
            total += file.Content.Length;
        }
        return new(entries, options);
    }

    public static AssetBundle FromDirectory(string directory, AssetBundleOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        options ??= new();
        Validate(options);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var development = DevelopmentSource.TryCreate(root, options);
        if (development is null) return ReadDirectory(root, options);
        var bundle = development.Read();
        bundle.development = development;
        return bundle;
    }

    private static void CheckDirectory(string directory)
    {
        for (DirectoryInfo? ancestor = new(directory); ancestor is not null; ancestor = ancestor.Parent)
            RejectLink(ancestor.FullName);
    }

    private static AssetBundle ReadDirectory(string root, AssetBundleOptions options, string? generatedStyle = null,
        FrozenDictionary<string, AssetFile>? previous = null)
    {
        CheckDirectory(root);
        var files = new Dictionary<string, AssetFile>(StringComparer.Ordinal);
        // Keep the original module URLs and bytes, including dynamic imports and integrity hashes.
        var whiteLabel = Path.GetFileName(Path.TrimEndingDirectorySeparator(root)) == "wwwroot" &&
            File.Exists(Path.Combine(root, "..", "app.deployment.json")) &&
            !File.Exists(Path.Combine(root, "..", "netwiv.deployment.json"));
        var pending = new Stack<string>();
        pending.Push(root);
        long total = 0;
        int visitedDirectories = 0;
        while (pending.TryPop(out string? current))
        {
            var entries = Directory.EnumerateFileSystemEntries(current);
            if (current == root && generatedStyle is not null) entries = entries.Append(generatedStyle);
            foreach (string path in entries)
            {
                FileAttributes attributes = RejectLink(path);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (path == generatedStyle) throw new InvalidDataException("The scoped stylesheet must be a file.");
                    // Bound empty directory trees as well as file contents.
                    if (++visitedDirectories > options.MaximumFileCount)
                        throw new InvalidDataException("The asset directory contains too many directories.");
                    pending.Push(path);
                    continue;
                }
                if (files.Count >= options.MaximumFileCount)
                    throw new InvalidDataException("The asset bundle contains too many files.");
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
                long length = stream.Length;
                if (length > options.MaximumFileBytes || length > options.MaximumTotalBytes - total)
                    throw new InvalidDataException("The asset bundle exceeds its configured limits.");
                var key = path == generatedStyle ? Path.GetFileName(path) :
                    Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (whiteLabel && (key == "_desktop-bridge.js" || key.StartsWith("_desktop-bridge/", StringComparison.Ordinal)))
                    key = "netwiv-desktop" + key["_desktop-bridge".Length..];
                ValidatePath(key);
                AssetFile asset;
                if (previous is not null && previous.TryGetValue(key, out var prior) &&
                    prior.Content.Length == length && Matches(stream, prior.Content.Span))
                {
                    asset = prior;
                }
                else
                {
                    // Unlike FromFiles, directory reads already own their immutable snapshot.
                    var bytes = GC.AllocateUninitializedArray<byte>(checked((int)length));
                    stream.ReadExactly(bytes);
                    asset = new(key, bytes, Mime(key));
                }
                if (stream.ReadByte() != -1)
                    throw new IOException("An asset changed while being loaded.");
                if (!files.TryAdd(key, asset)) throw new InvalidDataException("Duplicate asset path.");
                total += length;
            }
        }
        return new(files, options);
    }

    // Editor saves can preserve both size and timestamp. Check the bytes before
    // reusing an immutable development asset, including on coalesced signals.
    private static bool Matches(FileStream stream, ReadOnlySpan<byte> content)
    {
        Span<byte> buffer = stackalloc byte[16 * 1024];
        while (!content.IsEmpty)
        {
            var chunk = buffer[..Math.Min(content.Length, buffer.Length)];
            stream.ReadExactly(chunk);
            if (!chunk.SequenceEqual(content[..chunk.Length]))
            {
                stream.Position = 0;
                return false;
            }
            content = content[chunk.Length..];
        }
        return true;
    }

    public ValueTask<ResourceResponse> HandleAsync(ResourceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsLocalOrigin(request.Uri)) return ValueTask.FromResult(Error(403));
        if (request.Method is not ("GET" or "HEAD")) return ValueTask.FromResult(Error(405));
        if (!TryRequestPath(request.Uri, out string? path)) return ValueTask.FromResult(Error(400));
        var file = _protectedFiles is null ? _files.GetValueOrDefault(path) : _protectedFiles.GetValueOrDefault(path)?.Value;
        if (file is null) return ValueTask.FromResult(Error(404));
        // RFC 9110 section 14: only GET supports Range. Without a stored validator,
        // If-Range cannot match, so send the whole representation instead.
        if (request.Method == "GET" && request.Headers.Count > 0)
        {
            string? range = null;
            for (var i = 0; i < request.Headers.Count; i++)
            {
                var header = request.Headers[i];
                if (header.Key.Equals("If-Range", StringComparison.OrdinalIgnoreCase)) { range = null; break; }
                if (!header.Key.Equals("Range", StringComparison.OrdinalIgnoreCase)) continue;
                if (range is not null) { range = null; break; } // Ignore multi-range requests.
                range = header.Value;
            }
            if (range is not null && TryRange(range, file.Content.Length, out long offset, out long length, out bool unsatisfiable))
            {
                string contentRange = unsatisfiable ? $"bytes */{file.Content.Length}" : $"bytes {offset}-{offset + length - 1}/{file.Content.Length}";
                KeyValuePair<string, string>[] headers = [.. _headers, new("Content-Range", contentRange)];
                return ValueTask.FromResult(unsatisfiable
                    ? new ResourceResponse(416, file.ContentType!, ReadOnlyMemory<byte>.Empty, headers)
                    : new ResourceResponse(206, file.ContentType!, file.Content.Slice(checked((int)offset), checked((int)length)), headers));
            }
        }
        // HEAD carries the GET representation to the backend so it can preserve Content-Length.
        // The native backend suppresses the body transfer; the immutable bytes are not copied.
        return ValueTask.FromResult(new ResourceResponse(200, file.ContentType!, file.Content, _headers));
    }

    // A single byte range is enough for browser seeking; multipart/unknown units are ignored.
    // Snapshot bytes stay bounded and a partial response shares their immutable storage.
    internal static bool TryRange(string value, long total, out long offset, out long length, out bool unsatisfiable)
    {
        offset = 0; length = total; unsatisfiable = false;
        ReadOnlySpan<char> text = value.AsSpan().Trim();
        if (!text.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || text.Contains(',')) return false;
        text = text[6..];
        int dash = text.IndexOf('-');
        if (text.Length > 128 || dash < 0 || text[(dash + 1)..].Contains('-') || total == 0)
        { unsatisfiable = true; return true; }
        var first = text[..dash];
        var last = text[(dash + 1)..];
        if (first.IsEmpty)
        {
            if (!ulong.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out ulong suffix) || suffix == 0)
                unsatisfiable = true;
            else { length = (long)Math.Min(suffix, (ulong)total); offset = total - length; }
        }
        else if (!ulong.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out ulong start) || start >= (ulong)total)
            unsatisfiable = true;
        else
        {
            ulong end = (ulong)total - 1;
            if (!last.IsEmpty && (!ulong.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out end) || end < start))
                unsatisfiable = true;
            else { offset = (long)start; length = (long)(Math.Min(end, (ulong)total - 1) - start + 1); }
        }
        return true;
    }

    private ResourceResponse Error(int status) => new(status, "text/plain; charset=utf-8",
        Encoding.UTF8.GetBytes(status switch { 400 => "Bad request", 403 => "Forbidden", 405 => "Method not allowed", _ => "Not found" }), _headers);

    internal static bool IsLocalOrigin(Uri uri) => uri.IsAbsoluteUri && uri.UserInfo.Length == 0 &&
        uri.Fragment.Length == 0 && ((uri.Scheme == "https" && uri.Host == "netwiv.localhost" && uri.Port == 443) ||
        (uri.Scheme == "netwiv" && uri.Host == "app" && uri.Port == -1));

    private static bool TryRequestPath(Uri uri, out string path)
    {
        path = "";
        string escaped = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        if (escaped.Length == 0) { path = "index.html"; return true; }
        if (!escaped.Contains('%'))
        {
            path = escaped;
            return ValidPath(path);
        }
        // Reject separator escapes before unescaping so a key never changes its segment structure.
        if (escaped.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
            escaped.Contains("%5c", StringComparison.OrdinalIgnoreCase) || escaped.Contains("%00", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            path = Uri.UnescapeDataString(escaped);
            if (path.Length == 0) path = "index.html";
            return ValidPath(path);
        }
        catch (ArgumentException) { return false; }
    }

    internal static void ValidatePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!ValidPath(path))
            throw new ArgumentException("Asset paths must be unescaped relative URL paths without empty or traversal segments.", nameof(path));
    }

    private static bool ValidPath(string path)
    {
        if (path.Length is 0 or > 2048) return false;
        int start = 0;
        for (int i = 0; i <= path.Length; i++)
        {
            if (i == path.Length || path[i] == '/')
            {
                if (path.AsSpan(start, i - start) is "" or "." or "..") return false;
                start = i + 1;
            }
            else if (path[i] is '\\' or '%' or '?' or '#' or ':' || char.IsControl(path[i])) return false;
        }
        return !string.IsNullOrWhiteSpace(path);
    }

    private static FileAttributes RejectLink(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Asset directories must not contain symbolic links or reparse points.");
        return attributes;
    }

    internal static void Validate(AssetBundleOptions options)
    {
        if (options.MaximumFileCount <= 0 || options.MaximumFileBytes <= 0 || options.MaximumTotalBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        ValidateHeader(options.ContentSecurityPolicy);
    }

    internal static void ValidateHeader(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Any(static c => c < 0x20 || c == 0x7f)) throw new ArgumentException("Header values must not contain control characters.");
    }

    internal static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8", ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8", ".json" or ".map" => "application/json", ".svg" => "image/svg+xml",
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
        ".gif" => "image/gif", ".avif" => "image/avif", ".pdf" => "application/pdf",
        ".mp4" or ".m4v" => "video/mp4", ".webm" => "video/webm", ".ogv" => "video/ogg",
        ".mp3" => "audio/mpeg", ".m4a" => "audio/mp4", ".ogg" or ".opus" => "audio/ogg", ".wav" => "audio/wav",
        ".ico" => "image/x-icon", ".woff" => "font/woff", ".woff2" => "font/woff2",
        ".wasm" => "application/wasm", ".txt" => "text/plain; charset=utf-8", _ => "application/octet-stream"
    };
}
