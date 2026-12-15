using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace NetWiv.Desktop.Extensions;

[Flags]
public enum FilePermissions { None = 0, Read = 1, Write = 2, Watch = 4 }
public sealed record FileEntry(string Name, bool IsDirectory, long? Length);
public sealed record FileChange(WatcherChangeTypes Kind, string Path, string? PreviousPath = null);
public enum FileEntryKind { File, Directory, SymbolicLink }
public sealed record FileMetadata(string Path, FileEntryKind Kind, long? Length, DateTimeOffset? CreatedUtc, DateTimeOffset? ModifiedUtc, bool IsReadOnly);

/// <summary>A host-created scope. Paths are relative, links are rejected; this is not an OS sandbox against concurrent directory replacement.</summary>
public sealed class ScopedFileSystem : IDisposable
{
    private readonly string root;
    private readonly FilePermissions permissions;
    private readonly int maximumBytes;
    private readonly object gate = new();
    private readonly HashSet<FileWatch> watches = [];
    private readonly HashSet<ScopedFileLease> handles = [];
    private readonly Dictionary<long, Rule> rules = [];
    private long nextRule;
    private bool disposed;
    internal int MaximumBytes => maximumBytes;
    private TaskCompletionSource? watchesChanged;

    internal async Task WaitForWatchCountAsync(int expected, CancellationToken cancellation)
    {
        while (true)
        {
            Task changed;
            lock (gate)
            {
                if (watches.Count == expected) return;
                ObjectDisposedException.ThrowIf(disposed, this);
                watchesChanged ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                changed = watchesChanged.Task;
            }
            await changed.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private void NotifyWatchesChanged()
    {
        watchesChanged?.TrySetResult();
        watchesChanged = null;
    }

    internal int ActiveWatchCount { get { lock (gate) return watches.Count; } }

    /// <summary>Adds a host-owned subtree grant. Disposing its lease removes the grant and revokes affected handles/watches.</summary>
    public IDisposable Allow(string path, FilePermissions granted) => AddRule(path, granted, true);
    /// <summary>Adds a host-owned subtree denial. Denials override initial permissions and dynamic grants.</summary>
    public IDisposable Deny(string path, FilePermissions denied) => AddRule(path, denied, false);
    private IDisposable AddRule(string path, FilePermissions selected, bool allow)
    {
        if (selected == FilePermissions.None || (selected & ~(FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch)) != 0)
            throw new ArgumentOutOfRangeException(nameof(selected));
        var full = Resolve(path, FilePermissions.None, allowLeafLink: true);
        long key;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (rules.Count >= 1024) throw new InvalidOperationException("The filesystem policy rule limit was reached.");
            key = ++nextRule;
            rules.Add(key, new(full, selected, allow));
        }
        RevalidateOwners();
        return new RuleLease(this, key);
    }
    private void RemoveRule(long key)
    {
        lock (gate) if (disposed || !rules.Remove(key)) return;
        RevalidateOwners();
    }
    private void RevalidateOwners()
    {
        ScopedFileLease[] open;
        FileWatch[] active;
        lock (gate) { open = handles.ToArray(); active = watches.ToArray(); }
        foreach (var handle in open) if (!handle.Revalidate()) handle.Dispose();
        foreach (var watch in active) if (!watch.Revalidate()) watch.Dispose();
    }
    private bool Allows(string full, FilePermissions required)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var allowed = permissions;
            foreach (var rule in rules.Values)
            {
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                var prefix = Path.EndsInDirectorySeparator(rule.Path) ? rule.Path : rule.Path + Path.DirectorySeparatorChar;
                if (!string.Equals(full, rule.Path, comparison) && !full.StartsWith(prefix, comparison)) continue;
                if (!rule.Allow && (rule.Permissions & required) != 0) return false;
                if (rule.Allow) allowed |= rule.Permissions;
            }
            return (allowed & required) == required;
        }
    }

    public ScopedFileSystem(string root, FilePermissions permissions, int maximumBytes = 16 * 1024 * 1024)
    {
        if (maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if ((permissions & ~(FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch)) != 0)
            throw new ArgumentOutOfRangeException(nameof(permissions));
        this.root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        this.permissions = permissions;
        this.maximumBytes = maximumBytes;
        if (!Directory.Exists(this.root)) throw new DirectoryNotFoundException("The scope root must already exist.");
        CheckLinks(this.root);
    }

    public async Task<byte[]> ReadAsync(string path, CancellationToken cancellation = default)
    {
        FileStream opened;
        lock (gate) opened = new FileStream(Resolve(path, FilePermissions.Read), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        await using var stream = opened;
        var bytes = await BoundedIO.ReadAsync(stream, maximumBytes, cancellation).ConfigureAwait(false);
        Resolve(path, FilePermissions.Read);
        return bytes;
    }

    public async Task WriteAsync(string path, ReadOnlyMemory<byte> data, CancellationToken cancellation = default)
    {
        if (data.Length > maximumBytes) throw new IOException("The file exceeds the configured size limit.");
        var resolved = ResolveChild(path, FilePermissions.Write);
        await AtomicFile.WriteAsync(resolved, data, temporary => OpenStaging(path, temporary), temporary =>
        {
            lock (gate) File.Move(temporary, Resolve(path, FilePermissions.Write), true);
        }, cancellation).ConfigureAwait(false);
    }
    private FileStream OpenStaging(string destination, string temporary)
    {
        lock (gate)
        {
            ResolveChild(destination, FilePermissions.Write);
            return new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        }
    }

    internal async Task<long> WriteFromStreamAsync(string path, Stream source, int limit,
        Func<long, CancellationToken, ValueTask>? progress, CancellationToken cancellation)
    {
        var destination = ResolveChild(path, FilePermissions.Write);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".netwiv-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            long total = 0;
            await using (var file = OpenStaging(path, temporary))
            {
                var buffer = new byte[Math.Min(65536, limit)];
                while (true)
                {
                    Resolve(path, FilePermissions.Write);
                    var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, (long)limit - total + 1)), cancellation).ConfigureAwait(false);
                    Resolve(path, FilePermissions.Write);
                    if (read == 0) break;
                    if (total + read > limit) throw new IOException("The download exceeds the configured file bound.");
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                    total += read;
                    if (progress is not null) await progress(total, cancellation).ConfigureAwait(false);
                }
                await file.FlushAsync(cancellation).ConfigureAwait(false);
                file.Flush(true);
            }
            cancellation.ThrowIfCancellationRequested();
            lock (gate) File.Move(temporary, Resolve(path, FilePermissions.Write), true);
            return total;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public IReadOnlyList<FileEntry> Enumerate(string path = ".", int maximumEntries = 10000)
    {
        if (maximumEntries <= 0) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        var entries = new List<FileEntry>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(Resolve(path, FilePermissions.Read)))
        {
            if (entries.Count == maximumEntries) throw new IOException("The directory exceeds the configured entry limit.");
            Resolve(Path.GetRelativePath(root, entry), FilePermissions.Read);
            var directory = Directory.Exists(entry);
            entries.Add(new(Path.GetFileName(entry), directory, directory ? null : new FileInfo(entry).Length));
        }
        return entries;
    }

    public void CreateDirectory(string path)
    {
        lock (gate)
        {
            var full = Resolve(path, FilePermissions.Write);
            for (var missing = full; missing is not null && !Directory.Exists(missing); missing = Path.GetDirectoryName(missing))
                Resolve(Path.GetRelativePath(root, missing), FilePermissions.Write);
            Directory.CreateDirectory(full);
        }
    }
    public void DeleteFile(string path) { lock (gate) File.Delete(Resolve(path, FilePermissions.Write)); }
    public void DeleteDirectory(string path) { lock (gate) Directory.Delete(ResolveChild(path, FilePermissions.Write), false); }
    public void MoveFile(string source, string destination, bool overwrite = false)
    {
        lock (gate) File.Move(ResolveChild(source, FilePermissions.Write), ResolveChild(destination, FilePermissions.Write), overwrite);
    }

    public FileMetadata Stat(string path) => Metadata(Resolve(path, FilePermissions.Read));
    public FileMetadata LStat(string path)
    {
        var full = Resolve(path, FilePermissions.Read, allowLeafLink: true);
        return Metadata(full);
    }
    private FileMetadata Metadata(string full)
    {
        var attributes = File.GetAttributes(full);
        var relative = Path.GetRelativePath(root, full);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            return new(relative, FileEntryKind.SymbolicLink, null, null, null, (attributes & FileAttributes.ReadOnly) != 0);
        var directory = (attributes & FileAttributes.Directory) != 0;
        return new(relative, directory ? FileEntryKind.Directory : FileEntryKind.File, directory ? null : new FileInfo(full).Length,
            File.GetCreationTimeUtc(full), File.GetLastWriteTimeUtc(full), (attributes & FileAttributes.ReadOnly) != 0);
    }
    public IReadOnlyList<FileMetadata> EnumerateRecursive(string path = ".", int maximumEntries = 10000, int maximumDepth = 64)
    {
        if (maximumEntries <= 0 || maximumDepth < 0) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
        var entries = new List<FileMetadata>();
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((Resolve(path, FilePermissions.Read), 0));
        while (pending.TryPop(out var directory))
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(directory.Path))
            {
                if (entries.Count == maximumEntries) throw new IOException("The tree exceeds the configured entry limit.");
                Resolve(Path.GetRelativePath(root, child), FilePermissions.Read);
                var metadata = Metadata(child);
                entries.Add(metadata);
                if (metadata.Kind == FileEntryKind.Directory)
                {
                    if (directory.Depth == maximumDepth) throw new IOException("The tree exceeds the configured depth limit.");
                    pending.Push((child, directory.Depth + 1));
                }
            }
        }
        return entries;
    }
    public long Size(string path, bool recursive = false)
    {
        var metadata = Stat(path);
        if (metadata.Kind == FileEntryKind.File) return metadata.Length!.Value;
        if (!recursive) throw new ArgumentException("Directory size requires recursive traversal.", nameof(recursive));
        long total = 0;
        foreach (var entry in EnumerateRecursive(path)) total = checked(total + (entry.Length ?? 0));
        return total;
    }
    public async Task CopyFileAsync(string source, string destination, bool overwrite = false, CancellationToken cancellation = default)
    {
        var bytes = await ReadAsync(source, cancellation).ConfigureAwait(false);
        var target = ResolveChild(destination, FilePermissions.Write);
        await AtomicFile.WriteAsync(target, bytes, temporary => OpenStaging(destination, temporary), temporary =>
        {
            lock (gate)
            {
                Resolve(source, FilePermissions.Read);
                File.Move(temporary, ResolveChild(destination, FilePermissions.Write), overwrite);
            }
        }, cancellation).ConfigureAwait(false);
    }
    public async Task CopyDirectoryAsync(string source, string destination, bool overwrite = false, CancellationToken cancellation = default)
    {
        var from = Resolve(source, FilePermissions.Read);
        var to = ResolveChild(destination, FilePermissions.Write);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = Path.EndsInDirectorySeparator(from) ? from : from + Path.DirectorySeparatorChar;
        if (string.Equals(from, to, comparison) || to.StartsWith(prefix, comparison))
            throw new ArgumentException("A directory cannot be copied into itself.", nameof(destination));
        var entries = EnumerateRecursive(source);
        cancellation.ThrowIfCancellationRequested();
        CreateDirectory(destination);
        foreach (var entry in entries)
        {
            cancellation.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(from, Path.Combine(root, entry.Path));
            var target = Path.Combine(destination, relative);
            if (entry.Kind == FileEntryKind.Directory) CreateDirectory(target);
            else await CopyFileAsync(entry.Path, target, overwrite, cancellation).ConfigureAwait(false);
        }
    }
    public void DeleteRecursive(string path, CancellationToken cancellation = default)
    {
        ResolveChild(path, FilePermissions.Write);
        // Read permission is required to enumerate what will be removed. Preflight rejects links before mutations.
        var entries = EnumerateRecursive(path);
        foreach (var entry in entries.Reverse())
        {
            cancellation.ThrowIfCancellationRequested();
            if (entry.Kind == FileEntryKind.Directory) DeleteDirectory(entry.Path); else DeleteFile(entry.Path);
        }
        cancellation.ThrowIfCancellationRequested();
        DeleteDirectory(path);
    }
    public ScopedFileLease Open(string path, FileMode mode = FileMode.Open, FileAccess access = FileAccess.Read)
    {
        if (!Enum.IsDefined(mode) || !Enum.IsDefined(access)) throw new ArgumentOutOfRangeException(nameof(mode));
        var required = ((access & FileAccess.Read) != 0 ? FilePermissions.Read : FilePermissions.None)
            | ((access & FileAccess.Write) != 0 || mode != FileMode.Open ? FilePermissions.Write : FilePermissions.None);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var resolved = ResolveChild(path, required);
            var stream = new FileStream(resolved, mode, access, FileShare.Read, 81920, FileOptions.Asynchronous);
            var handle = new ScopedFileLease(stream, maximumBytes, Remove, () => Resolve(path, required));
            handles.Add(handle);
            return handle;
        }
    }
    public async Task TruncateAsync(string path, long length, CancellationToken cancellation = default)
    {
        await using var file = Open(path, FileMode.Open, FileAccess.Write);
        await file.SetLengthAsync(length, cancellation).ConfigureAwait(false);
    }

    public FileWatch Watch(string path = ".", bool recursive = false, int capacity = 128)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var resolved = Resolve(path, FilePermissions.Watch);
            var watch = new FileWatch(this, resolved, recursive, capacity);
            watches.Add(watch);
            NotifyWatchesChanged();
            return watch;
        }
    }

    internal void Remove(FileWatch watch)
    {
        lock (gate)
            if (watches.Remove(watch)) NotifyWatchesChanged();
    }
    internal void Remove(ScopedFileLease handle) { lock (gate) handles.Remove(handle); }
    internal string Relative(string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        Resolve(relative, FilePermissions.Watch);
        return relative;
    }

    internal string Resolve(string path, FilePermissions required, bool allowLeafLink = false)
    {
        lock (gate) ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (Path.IsPathRooted(path) || path.Contains('\0') || path.Contains(':') ||
            path.Split(['/', '\\']).Any(segment => segment == ".."))
            throw new UnauthorizedAccessException("Only paths inside the granted root are permitted.");
        var full = Path.GetFullPath(Path.Combine(root, path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!string.Equals(full, root, comparison) && !full.StartsWith(prefix, comparison))
            throw new UnauthorizedAccessException("The path leaves the granted root.");
        if (!Allows(full, required)) throw new UnauthorizedAccessException("The operation is outside the current host-granted scope.");
        CheckLinks(allowLeafLink && !string.Equals(full, root, comparison) ? Path.GetDirectoryName(full)! : full);
        return full;
    }

    internal string ResolveChild(string path, FilePermissions required)
    {
        var full = Resolve(path, required);
        if (string.Equals(full, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The root cannot be moved or removed.");
        return full;
    }

    private static void CheckLinks(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException("Symbolic links and reparse points are outside this scope.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public void Dispose()
    {
        FileWatch[] snapshot;
        ScopedFileLease[] openHandles;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            snapshot = watches.ToArray();
            openHandles = handles.ToArray();
            watches.Clear();
            NotifyWatchesChanged();
            handles.Clear();
        }
        foreach (var watch in snapshot) watch.Dispose();
        foreach (var handle in openHandles) handle.Dispose();
    }
    private sealed record Rule(string Path, FilePermissions Permissions, bool Allow);
    private sealed class RuleLease(ScopedFileSystem owner, long key) : IDisposable
    {
        private ScopedFileSystem? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.RemoveRule(key);
    }
}

public sealed class FileWatch : IDisposable
{
    private readonly ScopedFileSystem owner;
    private readonly FileSystemWatcher watcher;
    private readonly Channel<FileChange> changes;
    private int disposed;
    private int reading;
    private readonly string path;
    internal FileWatch(ScopedFileSystem owner, string path, bool recursive, int capacity)
    {
        this.owner = owner;
        this.path = path;
        changes = Channel.CreateBounded<FileChange>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        watcher = new FileSystemWatcher(path) { IncludeSubdirectories = recursive };
        watcher.Created += Changed;
        watcher.Changed += Changed;
        watcher.Deleted += Changed;
        watcher.Renamed += Renamed;
        watcher.Error += (_, args) => Fail(args.GetException());
        try { watcher.EnableRaisingEvents = true; }
        catch { watcher.Dispose(); throw; }
    }

    private void Changed(object sender, FileSystemEventArgs args) => Publish(args.ChangeType, args.FullPath, null);
    private void Renamed(object sender, RenamedEventArgs args) => Publish(args.ChangeType, args.FullPath, args.OldFullPath);
    // The native callbacks and deterministic adapter tests use the same admission/error path.
    internal void Publish(WatcherChangeTypes kind, string path, string? previous)
    {
        try
        {
            var change = new FileChange(kind, owner.Relative(path), previous is null ? null : owner.Relative(previous));
            if (!changes.Writer.TryWrite(change)) Fail(new IOException("The watch buffer overflowed; rescan the scope before resuming."));
        }
        catch (Exception error) when (error is UnauthorizedAccessException or ObjectDisposedException) { /* A changed host policy can suppress a subtree event. */ }
        catch (Exception error) { Fail(error); }
    }
    internal void Fail(Exception error) { changes.Writer.TryComplete(error); Dispose(); }

    public async IAsyncEnumerable<FileChange> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellation = default)
    {
        if (Interlocked.Exchange(ref reading, 1) != 0) throw new InvalidOperationException("A watch has one reader.");
        try
        {
            await foreach (var change in changes.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
            {
                try
                {
                    owner.Resolve(change.Path, FilePermissions.Watch);
                    if (change.PreviousPath is { } previous) owner.Resolve(previous, FilePermissions.Watch);
                }
                catch (UnauthorizedAccessException) { continue; }
                catch (ObjectDisposedException) { break; }
                yield return change;
            }
        }
        finally { Dispose(); }
    }

    internal bool Revalidate()
    {
        try { owner.Relative(path); return true; }
        catch (Exception error) when (error is UnauthorizedAccessException or ObjectDisposedException) { return false; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        watcher.Dispose();
        changes.Writer.TryComplete();
        owner.Remove(this);
    }
}
