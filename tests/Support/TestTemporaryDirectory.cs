namespace NetWiv.Desktop.Testing;

internal static class TestTemporaryDirectory
{
    // Only fixture creation resolves the host's temporary-directory aliases. Product scopes still reject links.
    internal static string Create(string prefix)
    {
        var parent = Path.GetFullPath(Path.GetTempPath());
        for (var links = 0; links < 64; links++)
        {
            var root = Path.GetPathRoot(parent)!;
            var segments = parent[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            var resolved = false;
            for (var index = 0; index < segments.Length; index++)
            {
                current = Path.Combine(current, segments[index]);
                if (new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true) is not { } target) continue;
                parent = Path.Combine([target.FullName, .. segments[(index + 1)..]]);
                resolved = true;
                break;
            }
            if (!resolved) return Directory.CreateDirectory(Path.Combine(parent, prefix + Guid.NewGuid().ToString("N"))).FullName;
        }
        throw new IOException("The fixture temporary-directory link chain is too deep.");
    }
}
