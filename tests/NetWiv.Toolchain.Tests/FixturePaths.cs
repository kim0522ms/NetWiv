internal static class FixturePaths
{
    // Resolve only the fixture's chosen base. Product inputs and malicious-link tests stay unchanged.
    internal static string TemporaryBase { get; } = PhysicalTemporaryBase();

    private static string PhysicalTemporaryBase()
    {
        var requested = Path.GetFullPath(Path.GetTempPath());
        var resolved = Path.GetPathRoot(requested)!;
        foreach (var segment in Path.GetRelativePath(resolved, requested).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            var component = new DirectoryInfo(Path.Combine(resolved, segment));
            resolved = component.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? component.FullName;
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }
}
