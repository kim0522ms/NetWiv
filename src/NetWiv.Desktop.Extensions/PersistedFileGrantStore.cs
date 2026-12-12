namespace NetWiv.Desktop.Extensions;

public enum FileGrantKind { File, Directory }
/// <summary>A persisted selection is a candidate for host reapproval, never filesystem authority.</summary>
public sealed record PersistedFileGrant(string Id, string Path, FileGrantKind Kind, FilePermissions Permissions,
    bool Recursive = false, DateTimeOffset? ExpiresAt = null);

/// <summary>Persists host-selected candidates. Restoration always requires a fresh host decision per exact record.</summary>
/// <remarks>Link checks are defense in depth, not an OS sandbox against concurrent replacement.
/// This store never activates a scope, opens a guest lease or treats JSON/path possession as authorization.</remarks>
public sealed class PersistedFileGrantStore : IAsyncDisposable
{
    private readonly JsonStore<PersistedFileGrant[]> store;
    public PersistedFileGrantStore(ScopedFileSystem files, string path = "file-grants.json") =>
        store = new(files, path, UtilityJsonContext.Default.PersistedFileGrantArray, () => []);

    /// <summary>Call only from trusted host selection code. This records a candidate, not an active grant.</summary>
    public async Task RememberAsync(PersistedFileGrant grant, CancellationToken cancellation = default)
    {
        Validate(grant);
        grant = grant with { Path = System.IO.Path.GetFullPath(grant.Path) };
        ValidateExistingPath(grant);
        await store.UpdateAsync(current =>
        {
            ValidateRecords(current);
            var updated = current.Where(item => item.Id != grant.Id).Append(grant).ToArray();
            if (updated.Length > 256) throw new InvalidDataException("The persisted grant store is full.");
            return updated;
        }, cancellation).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PersistedFileGrant>> LoadCandidatesAsync(CancellationToken cancellation = default)
    {
        var candidates = await store.LoadAsync(cancellation).ConfigureAwait(false);
        ValidateRecords(candidates);
        return candidates;
    }

    public async Task<IReadOnlyList<PersistedFileGrant>> RestoreAsync(
        Func<PersistedFileGrant, CancellationToken, ValueTask<bool>> approveByHost, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(approveByHost);
        var approved = new List<PersistedFileGrant>();
        foreach (var candidate in await LoadCandidatesAsync(cancellation).ConfigureAwait(false))
        {
            cancellation.ThrowIfCancellationRequested();
            if (candidate.ExpiresAt is { } expiry && expiry <= DateTimeOffset.UtcNow) continue;
            ValidateExistingPath(candidate);
            if (!await approveByHost(candidate, cancellation).ConfigureAwait(false)) continue;
            cancellation.ThrowIfCancellationRequested();
            // The host may have displayed a dialog while the selected entry changed.
            ValidateExistingPath(candidate);
            if (candidate.ExpiresAt is null || candidate.ExpiresAt > DateTimeOffset.UtcNow) approved.Add(candidate);
        }
        return approved;
    }

    public async Task ForgetAsync(string id, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await store.UpdateAsync(items => items.Where(item => item.Id != id).ToArray(), cancellation).ConfigureAwait(false);
    }

    private static void ValidateRecords(PersistedFileGrant[] records)
    {
        if (records.Length > 256 || records.Select(item => item?.Id).Distinct(StringComparer.Ordinal).Count() != records.Length)
            throw new InvalidDataException("Invalid persisted grant collection.");
        foreach (var record in records) Validate(record);
    }
    private static void Validate(PersistedFileGrant grant)
    {
        if (grant is null || string.IsNullOrWhiteSpace(grant.Id) || grant.Id.Length > 256 ||
            string.IsNullOrWhiteSpace(grant.Path) || !System.IO.Path.IsPathFullyQualified(grant.Path) ||
            !Enum.IsDefined(grant.Kind) || grant.Kind == FileGrantKind.File && grant.Recursive ||
            grant.Permissions == FilePermissions.None || (grant.Permissions & ~(FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch)) != 0)
            throw new InvalidDataException("Invalid persisted file grant candidate.");
        if (grant.Path.Contains('\0')) throw new InvalidDataException("Invalid persisted file grant path.");
    }
    private static void ValidateExistingPath(PersistedFileGrant candidate)
    {
        var full = System.IO.Path.GetFullPath(candidate.Path);
        for (var path = full; path is not null; path = System.IO.Path.GetDirectoryName(path))
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Persisted selections cannot traverse symbolic links or reparse points.");
        var directory = (File.GetAttributes(full) & FileAttributes.Directory) != 0;
        if (directory != (candidate.Kind == FileGrantKind.Directory))
            throw new InvalidDataException("The persisted selection no longer has its approved entry type.");
    }
    public ValueTask DisposeAsync() => store.DisposeAsync();
}
