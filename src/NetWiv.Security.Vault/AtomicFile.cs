namespace NetWiv.Security.Vault;

internal static class AtomicFile
{
    // A seam for deterministic failure/cancellation assertions at the actual commit boundary.
    internal static void Write(string path, ReadOnlySpan<byte> ciphertext, CancellationToken cancellationToken,
        Action? beforeReplace = null)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.WriteThrough,
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.Write(ciphertext);
                stream.Flush(flushToDisk: true);
            }
            beforeReplace?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
            // Commit has happened; cancellation after the replacement cannot undo it.
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
