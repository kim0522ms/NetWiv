namespace NetWiv.Desktop.Extensions;

internal static class BoundedIO
{
    internal static async Task<byte[]> ReadAsync(Stream source, int maximumBytes, CancellationToken cancellation)
    {
        using var destination = new MemoryStream();
        var buffer = new byte[Math.Min(maximumBytes, 81920)];
        while (true)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, (long)maximumBytes - destination.Length + 1)), cancellation).ConfigureAwait(false);
            if (read == 0) return destination.ToArray();
            if (destination.Length + read > maximumBytes) throw new IOException("The content exceeds the configured size limit.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
        }
    }
}

internal static class AtomicFile
{
    // Same-directory rename gives atomic visibility. Flush(true) flushes the file;
    // it does not promise directory-entry durability across power loss on all OSes.
    internal static async Task WriteAsync(string destination, ReadOnlyMemory<byte> content, Func<string, FileStream> create, Action<string> commit, CancellationToken cancellation)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".netwiv-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = create(temporary))
            {
                await stream.WriteAsync(content, cancellation).ConfigureAwait(false);
                await stream.FlushAsync(cancellation).ConfigureAwait(false);
                stream.Flush(true);
            }
            cancellation.ThrowIfCancellationRequested();
            commit(temporary);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
