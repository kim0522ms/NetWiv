using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace NetWiv.Desktop.Assets;

/// <summary>File capabilities granted by trusted application code, owned by one WebView document.
/// A URL never contains or accepts a filesystem path. Compose one registry per WebView resource handler.</summary>
/// <remarks>The application chooses files (for example from a native picker) before granting them.
/// This is not a guest-supplied path scope resolver. A grant follows the opened file object even if
/// its path is renamed. File contents remain live; concurrent writers may produce a conflict response.</remarks>
public sealed class FileAssetRegistry : IDisposable
{
    private const string Prefix = "/_netwiv/files/";
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Uri origin;
    private readonly int maximumOpenFiles;
    private readonly int maximumRangeBytes;
    private readonly long maximumWholeFileBytes;
    private bool disposed;
    private int activeRequests;

    public FileAssetRegistry(Uri origin, int maximumOpenFiles = 64, int maximumRangeBytes = 1024 * 1024,
        long maximumWholeFileBytes = 16 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (!AssetBundle.IsLocalOrigin(origin) || origin.AbsolutePath != "/" || origin.Query.Length != 0)
            throw new ArgumentException("Use the exact local asset origin.", nameof(origin));
        if (maximumOpenFiles is < 1 or > 4096 || maximumRangeBytes < 1 || maximumWholeFileBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumOpenFiles));
        (this.origin, this.maximumOpenFiles, this.maximumRangeBytes, this.maximumWholeFileBytes) =
            (origin, maximumOpenFiles, maximumRangeBytes, maximumWholeFileBytes);
    }

    public FileAssetLease Grant(string path, CancellationToken documentLifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!documentLifetime.CanBeCanceled) throw new ArgumentException("A cancellable document lifetime is required.", nameof(documentLifetime));
        documentLifetime.ThrowIfCancellationRequested();
        SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        Entry entry;
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        try
        {
            _ = RandomAccess.GetLength(handle); // Reject non-seekable files before publishing a capability.
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (entries.Count >= maximumOpenFiles) throw new InvalidOperationException("The file capability budget is exhausted.");
                entry = new(handle, AssetBundle.Mime(path), documentLifetime);
                entries.Add(token, entry);
            }
        }
        catch { handle.Dispose(); throw; }
        var lease = new FileAssetLease(new Uri(origin, Prefix + token), () => Revoke(token, entry));
        Volatile.Write(ref entry.Lease, lease);
        lease.Register(documentLifetime);
        if (!entry.Active) lease.Dispose();
        return lease;
    }

    public bool Handles(Uri uri) => uri.IsAbsoluteUri && uri.AbsolutePath.StartsWith(Prefix, StringComparison.Ordinal);

    public ValueTask<ResourceResponse> HandleAsync(ResourceRequest request, CancellationToken cancellationToken = default) =>
        HandleCoreAsync(request, false, cancellationToken);

    /// <summary>Read the granted handle on demand. The same whole-file and range budgets apply.
    /// The consumer must dispose the response stream, including when it stops early.</summary>
    public ValueTask<ResourceResponse> HandleStreamAsync(ResourceRequest request, CancellationToken cancellationToken = default) =>
        HandleCoreAsync(request, true, cancellationToken);

    private async ValueTask<ResourceResponse> HandleCoreAsync(ResourceRequest request, bool stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!AssetBundle.IsLocalOrigin(request.Uri) || request.Uri.Scheme != origin.Scheme || request.Uri.Authority != origin.Authority)
            return Empty(403);
        if (request.Method is not ("GET" or "HEAD")) return Empty(405);
        if (!Handles(request.Uri) || request.Uri.Query.Length != 0) return Empty(404);
        string token = request.Uri.AbsolutePath[Prefix.Length..];
        Entry? entry;
        lock (gate)
        {
            if (disposed || !entries.TryGetValue(token, out entry)) return Empty(404);
        }
        if (entry.Lifetime.IsCancellationRequested || !entry.Active) return Empty(410);
        if (Interlocked.Increment(ref activeRequests) > 64)
        { Interlocked.Decrement(ref activeRequests); return Empty(429); }
        bool transferred = false;
        try
        {
            long total = RandomAccess.GetLength(entry.Handle);
            if (request.Method == "HEAD")
                return new ResourceResponse(200, entry.ContentType, ReadOnlyMemory<byte>.Empty, Headers()) { HeadRepresentationLength = total };
            string? range = null;
            bool ignoreRange = false;
            foreach (var pair in request.Headers)
            {
                if (pair.Key.Equals("If-Range", StringComparison.OrdinalIgnoreCase)) ignoreRange = true;
                if (!pair.Key.Equals("Range", StringComparison.OrdinalIgnoreCase)) continue;
                if (range is not null) ignoreRange = true;
                range = pair.Value;
            }
            long offset = 0, count = total;
            bool partial = !ignoreRange && range is not null && AssetBundle.TryRange(range, total, out offset, out count, out _);
            if (partial)
            {
                AssetBundle.TryRange(range!, total, out offset, out count, out bool invalid);
                if (invalid) return new(416, entry.ContentType, ReadOnlyMemory<byte>.Empty, Headers($"bytes */{total}"));
                count = Math.Min(count, maximumRangeBytes);
            }
            else if (total > maximumWholeFileBytes) return Empty(413);
            var headers = Headers(partial ? $"bytes {offset}-{offset + count - 1}/{total}" : null);
            if (stream)
            {
                var body = new FileBody(entry, offset, count, () => Interlocked.Decrement(ref activeRequests));
                transferred = true;
                return ResourceResponse.FromStream(partial ? 206 : 200, entry.ContentType, body, count, headers);
            }
            if (count > Array.MaxLength) return Empty(413);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entry.Lifetime);
            byte[] bytes = new byte[checked((int)count)];
            int read = 0;
            while (read < bytes.Length)
            {
                int received = await RandomAccess.ReadAsync(entry.Handle, bytes.AsMemory(read), offset + read, linked.Token).ConfigureAwait(false);
                if (received == 0) return Empty(409);
                read += received;
            }
            linked.Token.ThrowIfCancellationRequested();
            if (!entry.Active) return Empty(410);
            return new(partial ? 206 : 200, entry.ContentType, bytes, headers);
        }
        catch (ObjectDisposedException) { return Empty(410); }
        catch (IOException) { return Empty(409); }
        finally { if (!transferred) Interlocked.Decrement(ref activeRequests); }
    }

    private static KeyValuePair<string, string>[] Headers(string? range = null) => range is null
        ? [new("Cache-Control", "no-store"), new("Accept-Ranges", "bytes"), new("X-Content-Type-Options", "nosniff"), new("Content-Security-Policy", "sandbox; default-src 'none'")]
        : [new("Cache-Control", "no-store"), new("Accept-Ranges", "bytes"), new("X-Content-Type-Options", "nosniff"), new("Content-Security-Policy", "sandbox; default-src 'none'"), new("Content-Range", range)];
    private static ResourceResponse Empty(int status) => new(status, "text/plain", ReadOnlyMemory<byte>.Empty, Headers());

    private void Revoke(string token, Entry entry)
    {
        lock (gate)
        {
            if (entries.TryGetValue(token, out Entry? current) && ReferenceEquals(current, entry)) entries.Remove(token);
            entry.Active = false;
        }
        entry.Handle.Dispose();
    }

    public void Dispose()
    {
        Entry[] snapshot;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            snapshot = entries.Values.ToArray();
            entries.Clear();
            foreach (var entry in snapshot) entry.Active = false;
        }
        foreach (var entry in snapshot)
        {
            Volatile.Read(ref entry.Lease)?.Dispose();
            entry.Handle.Dispose();
        }
    }

    private sealed class FileBody(Entry entry, long start, long length, Action release) : Stream
    {
        private Action? onClose = release;
        private long position;
        public override bool CanRead => onClose is not null;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(onClose is null || !entry.Active, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entry.Lifetime);
            linked.Token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(buffer.Length, length - position);
            if (count == 0) return 0;
            int read = await RandomAccess.ReadAsync(entry.Handle, buffer[..count], start + position, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(onClose is null || !entry.Active, this);
            if (read == 0) throw new EndOfStreamException("The granted file was truncated during transfer.");
            position += read;
            return read;
        }
        protected override void Dispose(bool disposing)
        {
            Interlocked.Exchange(ref onClose, null)?.Invoke();
            base.Dispose(disposing);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Entry(SafeFileHandle handle, string contentType, CancellationToken lifetime)
    {
        internal SafeFileHandle Handle { get; } = handle;
        internal string ContentType { get; } = contentType;
        internal CancellationToken Lifetime { get; } = lifetime;
        internal FileAssetLease? Lease;
        internal volatile bool Active = true;
    }
}

public sealed class FileAssetLease : IDisposable
{
    private readonly object gate = new();
    private Action? revoke;
    private CancellationTokenRegistration registration;
    internal FileAssetLease(Uri uri, Action revoke) => (Uri, this.revoke) = (uri, revoke);
    public Uri Uri { get; }
    internal void Register(CancellationToken token)
    {
        lock (gate)
        {
            if (revoke is null) return;
            registration = token.Register(static value => ((FileAssetLease)value!).Dispose(), this);
            if (revoke is null) registration.Unregister();
        }
    }
    public void Dispose()
    {
        Action? action;
        lock (gate)
        {
            action = revoke;
            revoke = null;
            registration.Unregister();
        }
        action?.Invoke();
    }
}
