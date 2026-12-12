using System.Diagnostics;

namespace NetWiv.Desktop.Extensions;

public sealed record OpenSubmission(bool Submitted);
public sealed record RevealSubmission(bool Submitted, bool SelectionRequested);

/// <summary>Explicit scheme allowlist or scoped file selection. Submission acknowledges the OS launcher, not target application display.</summary>
public sealed class DesktopOpener
{
    private readonly HashSet<string> schemes;
    private readonly Func<string, CancellationToken, Task> launch;
    private readonly Func<string, CancellationToken, Task<bool>> reveal;
    public DesktopOpener(IEnumerable<string> allowedSchemes) : this(allowedSchemes, LaunchAsync, RevealAsync) { }
    public DesktopOpener(IEnumerable<string> allowedSchemes, Func<string, CancellationToken, Task> launcher)
        : this(allowedSchemes, launcher, async (path, token) => { await launcher(Path.GetDirectoryName(path)!, token).ConfigureAwait(false); return false; }) { }
    public DesktopOpener(IEnumerable<string> allowedSchemes, Func<string, CancellationToken, Task> launcher, Func<string, CancellationToken, Task<bool>> revealLauncher)
    {
        ArgumentNullException.ThrowIfNull(allowedSchemes);
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(revealLauncher);
        schemes = new(allowedSchemes, StringComparer.OrdinalIgnoreCase);
        if (schemes.Any(scheme => !Uri.CheckSchemeName(scheme) || scheme.ToLowerInvariant() is "file" or "javascript" or "vbscript" or "data"))
            throw new ArgumentException("Only external URI schemes may be granted; files use a scoped path.", nameof(allowedSchemes));
        launch = launcher;
        reveal = revealLauncher;
    }
    public async Task<OpenSubmission> OpenUriAsync(Uri destination, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.IsAbsoluteUri || !schemes.Contains(destination.Scheme) || destination.UserInfo.Length != 0)
            throw new UnauthorizedAccessException("The URI scheme is not granted by the host.");
        cancellation.ThrowIfCancellationRequested();
        await launch(destination.AbsoluteUri, cancellation).ConfigureAwait(false);
        return new(true);
    }
    public async Task<OpenSubmission> OpenFileAsync(ScopedFileSystem files, string path, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        var resolved = files.Resolve(path, FilePermissions.Read);
        if (!File.Exists(resolved) && !Directory.Exists(resolved)) throw new FileNotFoundException("The selected file does not exist.");
        cancellation.ThrowIfCancellationRequested();
        await launch(resolved, cancellation).ConfigureAwait(false);
        return new(true);
    }
    private static Task LaunchAsync(string target, CancellationToken cancellation) => Task.Run(() =>
    {
        cancellation.ThrowIfCancellationRequested();
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows()) start = new(target) { UseShellExecute = true };
        else
        {
            var executable = OperatingSystem.IsMacOS() ? "/usr/bin/open" : OperatingSystem.IsLinux() ? "/usr/bin/xdg-open" : throw new PlatformNotSupportedException();
            start = new(executable) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(target);
        }
        using var process = Process.Start(start);
        // External applications are not session-owned children and must not be killed on app shutdown.
    }, cancellation);
    public async Task<RevealSubmission> RevealFileAsync(ScopedFileSystem files, string path, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        var resolved = files.Resolve(path, FilePermissions.Read);
        if (!File.Exists(resolved) && !Directory.Exists(resolved)) throw new FileNotFoundException("The selected file does not exist.");
        cancellation.ThrowIfCancellationRequested();
        return new(true, await reveal(resolved, cancellation).ConfigureAwait(false));
    }
    private static Task<bool> RevealAsync(string target, CancellationToken cancellation) => Task.Run(() =>
    {
        cancellation.ThrowIfCancellationRequested();
        ProcessStartInfo start;
        var selects = false;
        if (OperatingSystem.IsWindows())
        {
            start = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false };
            start.ArgumentList.Add("/select,");
            start.ArgumentList.Add(target);
            selects = true;
        }
        else if (OperatingSystem.IsMacOS())
        {
            start = new("/usr/bin/open") { UseShellExecute = false };
            start.ArgumentList.Add("-R");
            start.ArgumentList.Add(target);
            selects = true;
        }
        else if (OperatingSystem.IsLinux())
        {
            start = new("/usr/bin/xdg-open") { UseShellExecute = false };
            start.ArgumentList.Add(Directory.Exists(target) ? target : Path.GetDirectoryName(target)!);
        }
        else throw new PlatformNotSupportedException();
        using var process = Process.Start(start);
        return selects;
    }, cancellation);
}
