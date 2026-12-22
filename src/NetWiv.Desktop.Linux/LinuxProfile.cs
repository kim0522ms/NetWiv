using System.Globalization;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

/// <summary>WebKit writes cookies and storage from a separate network process. It keeps working for a moment after
/// the last view of a context closes. A context that opens the profile before that never sees the final values.</summary>
internal static partial class LinuxProfile
{
    /// <summary>The existing directory of a persistent profile. Invalid options are reported by context creation.</summary>
    internal static string? Existing(WebViewOptions options)
    {
        var (directory, profile) = options.Context is { } context ? (context.Ephemeral ? null : context.Directory, context.ProfileId)
            : (options.ProfileDirectory, new BrowserContextOptions().ProfileId);
        if (directory is null || !Path.IsPathFullyQualified(directory) || string.IsNullOrWhiteSpace(profile)) return null;
        var path = Path.Combine(Path.GetFullPath(directory), profile);
        return Directory.Exists(path) ? path : null;
    }

    /// <summary>Whether a context that closed in this process, or an application that ended, still uses the profile.
    /// A profile of another running application is not awaited; its lock rejects the new context as before.</summary>
    internal static bool IsBeingReleased(string profile)
    {
        if (RealPath(profile) is not { } real) return false;
        var lockFile = LockFile(real);
        foreach (var engine in EnginesAt(real))
        {
            var parent = Parent(engine);
            if (parent != Environment.ProcessId && Holds(parent, lockFile)) return false;
            return true;
        }
        return Holds(Environment.ProcessId, lockFile);
    }

    internal static IReadOnlyList<int> Engines(string profile) => RealPath(profile) is { } real ? EnginesAt(real).ToArray() : [];

    private static string LockFile(string real) => Path.Combine(real, "." + PersistentIdentity.Original.ToLowerInvariant() + ".lock");

    private static IEnumerable<int> EnginesAt(string real)
    {
        string[] processes;
        try { processes = Directory.GetDirectories("/proc"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var process in processes)
        {
            if (!int.TryParse(Path.GetFileName(process), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) continue;
            // The kernel truncates process names to 15 characters.
            if (Read(process + "/comm")?.StartsWith("WebKitNetwork", StringComparison.Ordinal) == true && Holds(id, real)) yield return id;
        }
    }

    private static int Parent(int process)
    {
        // The name in parentheses can contain spaces. State and parent follow it.
        var stat = Read($"/proc/{process}/stat");
        var fields = stat?[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields is { Length: > 1 } && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent) ? parent : 0;
    }

    /// <summary>Whether the process has the file, or a file below the directory, open.</summary>
    private static bool Holds(int process, string path)
    {
        if (process <= 0) return false;
        try
        {
            foreach (var descriptor in Directory.EnumerateFileSystemEntries($"/proc/{process}/fd"))
            {
                string? target;
                try { target = new FileInfo(descriptor).LinkTarget; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                if (target is not null && target.StartsWith(path, StringComparison.Ordinal) && (target.Length == path.Length || target[path.Length] == '/')) return true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } // The process ended or belongs to another user.
        return false;
    }

    private static string? Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? RealPath(string path)
    {
        var resolved = realpath(path, 0);
        if (resolved == 0) return null;
        try { return Marshal.PtrToStringUTF8(resolved); }
        finally { free(resolved); }
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)] private static partial nint realpath(string path, nint resolved);
    [LibraryImport("libc")] private static partial void free(nint memory);
}
