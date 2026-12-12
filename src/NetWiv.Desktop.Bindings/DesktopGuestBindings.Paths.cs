namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    private void RegisterPaths(EndpointRegistry endpoints)
    {
        Add(endpoints, "path.separators", json.EmptyRequest, json.PathSeparators, (_, _) =>
            new(Path.DirectorySeparatorChar.ToString(), Path.PathSeparator.ToString()));
        Add(endpoints, "path.join", json.PathSegmentsRequest, json.String, (r, _) => NormalizePath(Path.Join(PathSegments(r.Paths))));
        Add(endpoints, "path.resolve", json.PathSegmentsRequest, json.String, (r, _) =>
        {
            var paths = PathSegments(r.Paths);
            return AbsolutePath(paths.Length == 0 ? "." : Path.Combine(paths));
        });
        Add(endpoints, "path.normalize", json.PathValueRequest, json.String, (r, _) => NormalizePath(r.Path));
        Add(endpoints, "path.relative", json.PathRelativeRequest, json.String, (r, _) =>
            Path.GetRelativePath(AbsolutePath(r.From), AbsolutePath(r.To)));
        Add(endpoints, "path.dirname", json.PathValueRequest, json.String, (r, _) =>
        {
            var path = NormalizePath(r.Path);
            var parent = Path.GetDirectoryName(path);
            return string.IsNullOrEmpty(parent) ? Path.IsPathRooted(path) ? path : "." : parent;
        });
        Add(endpoints, "path.basename", json.PathBasenameRequest, json.String, (r, _) =>
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(NormalizePath(r.Path)));
            if (r.Suffix is { } suffix && suffix.Length != 0 && name.EndsWith(PathText(suffix), StringComparison.Ordinal))
                name = name[..^suffix.Length];
            return name;
        });
        Add(endpoints, "path.extname", json.PathValueRequest, json.String, (r, _) => Path.GetExtension(PathText(r.Path)));
        Add(endpoints, "path.isAbsolute", json.PathValueRequest, json.Boolean, (r, _) => Path.IsPathFullyQualified(PathText(r.Path)));
    }

    private string AbsolutePath(string value) => Path.GetFullPath(PathText(value), pathBaseDirectory);
    private static string PathText(string value) => ValidateText(value, 64 * 1024);
    private static string[] PathSegments(string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length > 64) throw new ArgumentException("A path accepts at most 64 segments.");
        var length = 0;
        foreach (var value in values)
        {
            length = checked(length + PathText(value).Length);
            if (length > 64 * 1024) throw new ArgumentException("Path segments exceed 64 KiB.");
        }
        return values;
    }
    // Lexical normalization preserves relative paths and never consults the filesystem or process CWD.
    private static string NormalizePath(string value)
    {
        var path = PathText(value).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var root = Path.GetPathRoot(path) ?? "";
        var anchored = root.EndsWith(Path.DirectorySeparatorChar);
        var segments = new List<string>();
        foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count != 0 && segments[^1] != "..") { segments.RemoveAt(segments.Count - 1); continue; }
                if (anchored) continue;
            }
            segments.Add(segment);
        }
        var result = root + string.Join(Path.DirectorySeparatorChar, segments);
        return result.Length == 0 ? "." : result;
    }
}
