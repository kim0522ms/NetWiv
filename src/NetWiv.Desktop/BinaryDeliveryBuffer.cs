using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NetWiv.Desktop;

/// <summary>One reusable SOH buffer per binary stream, allocated only for an optional UTF8 sink.
/// Each stream has one native delivery in flight. The request limit bounds retained buffers to 256
/// per document; guest credits do not bound retained storage or native callback lifetimes.</summary>
internal sealed class BinaryDeliveryBuffer : IDisposable
{
    private const int MaximumChunkBytes = 48 * 1024;
    private const int MaximumScratchBytes = 80 * 1024 - 1;
    private const string Middle = "\",\"encoding\":\"base64\",\"data\":\"";
    private const string Suffix = "\"});}";
    private readonly string prefix;
    private readonly string nonce;
    private readonly CancellationToken lifetime;
    private readonly string? epoch;
    private readonly string? requestId;
    private readonly bool binaryBytes;
    private readonly CancellationToken requestCancellation;
    private readonly CancellationTokenRegistration cancellation;
    private byte[]? scratch;
    private int framingBytes;
    // Idle, active, revoked, active+revoked, disposed. Revocation cannot clear an active borrow.
    private int state;
    internal BinaryDeliveryBuffer(string prefix, string nonce, CancellationToken lifetime = default,
        string? epoch = null, string? requestId = null, CancellationToken requestCancellation = default, bool binaryBytes = false)
    {
        this.prefix = prefix;
        this.nonce = nonce;
        this.lifetime = lifetime;
        this.epoch = epoch;
        this.requestId = requestId;
        this.binaryBytes = binaryBytes;
        this.requestCancellation = requestCancellation;
        cancellation = lifetime.Register(static owner => ((BinaryDeliveryBuffer)owner!).Revoke(), this);
    }
    internal string CreateString(long sequence, ReadOnlyMemory<byte> bytes) => CreateString(prefix, sequence, bytes);

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
    internal async ValueTask DeliverAsync(IWebViewHost host, long sequence, ReadOnlyMemory<byte> bytes)
    {
        if (sequence < 0 || bytes.Length > MaximumChunkBytes) throw new ArgumentOutOfRangeException(nameof(sequence));
        var previous = Interlocked.CompareExchange(ref state, 1, 0);
        ObjectDisposedException.ThrowIf(previous == 4, this);
        if (previous is 2 or 3) throw new OperationCanceledException(lifetime);
        if (previous != 0) throw new InvalidOperationException("A binary stream already has a native delivery in flight.");
        var dirtyBytes = 0;
        GuardedUtf8DocumentScript? borrowed = null;
        GuardedBinaryDocumentChunk? rawBorrowed = null;
        try
        {
            if (host is IGuardedBinaryDocumentHost raw && epoch is not null && requestId is not null)
            {
                requestCancellation.ThrowIfCancellationRequested();
                rawBorrowed = new(host, nonce, epoch, requestId, sequence, bytes, requestCancellation) { BinaryBytes = binaryBytes };
                await raw.DeliverBinaryAsync(rawBorrowed).ConfigureAwait(false);
                return;
            }
            // An unusual backend-provided nonce can make the prefix large. Keep the existing string
            // behavior in that case rather than allocating a large-object scratch buffer or denying it.
            if (host is not IGuardedUtf8DocumentHost sink || !EnsureScratch(bytes.Length))
            {
                await host.EvaluateDocumentAsync(new GuardedDocumentScript(host, nonce, CreateString(prefix, sequence, bytes))).ConfigureAwait(false);
                return;
            }
            if (Volatile.Read(ref state) != 1) throw new OperationCanceledException(lifetime);
            // Clear the whole buffer if encoding fails, only the written range on normal completion.
            dirtyBytes = scratch!.Length;
            dirtyBytes = Encode(prefix, sequence, bytes.Span, scratch);
            borrowed = new GuardedUtf8DocumentScript(host, nonce, scratch.AsMemory(0, dirtyBytes));
            await sink.EvaluateDocumentAsync(borrowed).ConfigureAwait(false);
        }
        finally
        {
            borrowed?.Expire();
            rawBorrowed?.Expire();
            if (dirtyBytes != 0) CryptographicOperations.ZeroMemory(scratch.AsSpan(0, dirtyBytes));
            if (Interlocked.CompareExchange(ref state, 0, 1) == 3)
            {
                scratch = null;
                Volatile.Write(ref state, 2);
            }
        }
    }

    private bool EnsureScratch(int count)
    {
        if (framingBytes == 0)
        {
            var size = (long)Encoding.UTF8.GetByteCount(prefix) + 19 + Middle.Length + Suffix.Length;
            if (size + Base64.GetMaxEncodedToUtf8Length(MaximumChunkBytes) > MaximumScratchBytes) return false;
            framingBytes = (int)size;
        }
        var needed = framingBytes + Base64.GetMaxEncodedToUtf8Length(count);
        if (scratch is null || scratch.Length < needed)
        {
            var capacity = Math.Max(needed, scratch is null ? 1024 : scratch.Length * 2);
            scratch = new byte[Math.Min(capacity, framingBytes + Base64.GetMaxEncodedToUtf8Length(MaximumChunkBytes))];
        }
        return true;
    }

    private static int Encode(string prefix, long sequence, ReadOnlySpan<byte> bytes, Span<byte> destination)
    {
        var offset = Encoding.UTF8.GetBytes(prefix, destination);
        if (!Utf8Formatter.TryFormat(sequence, destination[offset..], out var digits)) throw new InvalidOperationException("Missing sequence space.");
        offset += digits;
        offset += Encoding.UTF8.GetBytes(Middle, destination[offset..]);
        var status = Base64.EncodeToUtf8(bytes, destination[offset..], out var consumed, out var written);
        if (status != OperationStatus.Done || consumed != bytes.Length) throw new InvalidOperationException("Missing base64 space.");
        offset += written;
        return offset + Encoding.UTF8.GetBytes(Suffix, destination[offset..]);
    }

    internal static string CreateString(string prefix, long sequence, ReadOnlyMemory<byte> bytes)
    {
        var digits = sequence == 0 ? 1 : 0;
        for (var remaining = sequence; remaining != 0; remaining /= 10) digits++;
        return string.Create(prefix.Length + digits + Middle.Length + ((bytes.Length + 2) / 3) * 4 + Suffix.Length,
            (prefix, sequence, bytes), static (destination, value) =>
        {
            value.prefix.AsSpan().CopyTo(destination);
            var offset = value.prefix.Length;
            value.sequence.TryFormat(destination[offset..], out var count, provider: CultureInfo.InvariantCulture);
            offset += count;
            Middle.AsSpan().CopyTo(destination[offset..]); offset += Middle.Length;
            Convert.TryToBase64Chars(value.bytes.Span, destination[offset..], out count);
            Suffix.AsSpan().CopyTo(destination[(offset + count)..]);
        });
    }

    private void Revoke()
    {
        while (true)
        {
            var observed = Volatile.Read(ref state);
            if (observed >= 2) return;
            if (Interlocked.CompareExchange(ref state, observed == 1 ? 3 : 2, observed) != observed) continue;
            if (observed == 0) scratch = null;
            return;
        }
    }

    public void Dispose()
    {
        while (true)
        {
            var observed = Volatile.Read(ref state);
            if (observed is 1 or 3) throw new InvalidOperationException("Native delivery must finish before its storage is disposed.");
            if (observed == 4) return;
            if (Interlocked.CompareExchange(ref state, 4, observed) != observed) continue;
            scratch = null;
            cancellation.Dispose();
            return;
        }
    }
}
