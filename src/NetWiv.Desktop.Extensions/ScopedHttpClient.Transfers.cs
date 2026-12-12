using System.Net;

namespace NetWiv.Desktop.Extensions;

public sealed record TransferProgress(string Direction, long Transferred, long? Total, int Attempt = 1);
public sealed record FileTransferResult(HttpStatusCode Status, Uri Destination, long Transferred);

public sealed partial class ScopedHttpClient
{
    /// <summary>Streams a successful response to an atomic scoped replacement. Failed/cancelled transfers preserve the prior destination.</summary>
    public async Task<FileTransferResult> DownloadFileAsync(Uri destination, ScopedFileSystem files, string path,
        Func<TransferProgress, CancellationToken, ValueTask>? progress = null,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(files);
        files.ResolveChild(path, FilePermissions.Write);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        operation.CancelAfter(timeout);
        var exchange = await OpenResponseAsync(HttpMethod.Get, destination, () => null, headers, operation.Token).ConfigureAwait(false);
        using var response = exchange.Response;
        response.EnsureSuccessStatusCode();
        var limit = Math.Min(maximumBytes, files.MaximumBytes);
        var length = response.Content.Headers.ContentLength;
        if (length > limit) throw new IOException("The response exceeds the configured transfer bound.");
        if (progress is not null) await progress(new("download", 0, length), operation.Token).ConfigureAwait(false);
        await using var source = await response.Content.ReadAsStreamAsync(operation.Token).ConfigureAwait(false);
        var count = await files.WriteFromStreamAsync(path, source, limit, progress is null ? null : (bytes, token) => progress(new("download", bytes, length), token), operation.Token).ConfigureAwait(false);
        return new(response.StatusCode, exchange.Destination, count);
    }

    /// <summary>Streams a scoped source through HttpContent. Redirects reopen/revalidate it and progress identifies each transmission attempt.</summary>
    public async Task<FileTransferResult> UploadFileAsync(HttpMethod method, Uri destination, ScopedFileSystem files, string path,
        Func<TransferProgress, CancellationToken, ValueTask>? progress = null,
        IReadOnlyDictionary<string, string>? headers = null, CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(files);
        if (method == HttpMethod.Get || method == HttpMethod.Head) throw new ArgumentException("A file upload requires a body-bearing HTTP method.", nameof(method));
        CheckDestination(destination);
        var metadata = files.Stat(path);
        if (metadata.Kind != FileEntryKind.File || metadata.Length is not { } length || length > maximumBytes || length > files.MaximumBytes)
            throw new IOException("The source exceeds the configured transfer bound or is not a file.");
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        operation.CancelAfter(timeout);
        var attempt = 0;
        var exchange = await OpenResponseAsync(method, destination, () => new ScopedFileContent(files, path, length, ++attempt, progress), headers, operation.Token).ConfigureAwait(false);
        using var response = exchange.Response;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maximumBytes) throw new IOException("The upload response exceeds the configured bound.");
        await using var body = await response.Content.ReadAsStreamAsync(operation.Token).ConfigureAwait(false);
        var buffer = new byte[Math.Min(maximumBytes, 65536)];
        long consumed = 0;
        while (true)
        {
            var read = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, (long)maximumBytes - consumed + 1)), operation.Token).ConfigureAwait(false);
            if (read == 0) break;
            consumed += read;
            if (consumed > maximumBytes) throw new IOException("The upload response exceeds the configured bound.");
        }
        return new(response.StatusCode, exchange.Destination, length);
    }

    private sealed class ScopedFileContent(ScopedFileSystem files, string path, long length, int attempt,
        Func<TransferProgress, CancellationToken, ValueTask>? progress) : HttpContent
    {
        protected override bool TryComputeLength(out long result) { result = length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => CopyAsync(stream, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellation) => CopyAsync(stream, cancellation);
        private async Task CopyAsync(Stream destination, CancellationToken cancellation)
        {
            await using var source = files.Open(path, FileMode.Open, FileAccess.Read);
            if (await source.GetLengthAsync(cancellation).ConfigureAwait(false) != length) throw new IOException("The upload source changed length before transmission.");
            if (progress is not null) await progress(new("upload", 0, length, attempt), cancellation).ConfigureAwait(false);
            long transferred = 0;
            while (transferred < length)
            {
                var bytes = await source.ReadAsync((int)Math.Min(Math.Min(65536, files.MaximumBytes), length - transferred), cancellation).ConfigureAwait(false);
                if (bytes.Length == 0) throw new IOException("The upload source ended before its declared length.");
                await destination.WriteAsync(bytes, cancellation).ConfigureAwait(false);
                transferred += bytes.Length;
                if (progress is not null) await progress(new("upload", transferred, length, attempt), cancellation).ConfigureAwait(false);
            }
            if (await source.GetLengthAsync(cancellation).ConfigureAwait(false) != length) throw new IOException("The upload source changed length during transmission.");
        }
    }
}
