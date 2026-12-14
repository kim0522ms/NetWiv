namespace NetWiv.Desktop;

/// <summary>Optional native binary reply transport. A completed operation means the internal receiver
/// has accepted the frame in order, or cancellation/error has quiesced every native use of the borrow.
/// This acknowledgement is independent of application stream consumption credit. Implementations
/// retain normal native admission checks and must not fall back after possible publication.</summary>
public interface IGuardedBinaryDocumentHost
{
    ValueTask DeliverBinaryAsync(GuardedBinaryDocumentChunk chunk);
}

/// <summary>A framework-created raw byte borrow for one exact WebView, document and stream item.
/// Bytes remain stable until the returned native operation terminates; they must not be retained
/// afterward. Native transports must preserve RequestId exactly (including embedded NUL), serialize
/// Sequence as an exact decimal string, and authenticate their internal receipt acknowledgement.
/// A paused receiver may remain pending until authoritative cancellation or normal receipt.</summary>
public sealed class GuardedBinaryDocumentChunk
{
    private readonly IWebViewHost target;
    private ReadOnlyMemory<byte> bytes;
    private int expired;
    internal GuardedBinaryDocumentChunk(IWebViewHost target, string documentNonce, string documentEpoch,
        string requestId, long sequence, ReadOnlyMemory<byte> bytes, CancellationToken requestCancellation)
    {
        if (sequence < 0 || bytes.Length > 48 * 1024) throw new ArgumentOutOfRangeException(nameof(sequence));
        this.target = target;
        DocumentNonce = documentNonce;
        DocumentEpoch = documentEpoch;
        RequestId = requestId;
        Sequence = sequence;
        this.bytes = bytes;
        RequestCancellation = requestCancellation;
    }
    internal bool BinaryBytes { get; init; }
    public string DocumentNonce { get; }
    public string DocumentEpoch { get; }
    public string RequestId { get; }
    public long Sequence { get; }
    public CancellationToken RequestCancellation { get; }
    public ReadOnlyMemory<byte> Bytes
    {
        get { ObjectDisposedException.ThrowIf(Volatile.Read(ref expired) != 0, this); return bytes; }
    }
    public void ValidateTarget(IWebViewHost candidate)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref expired) != 0, this);
        if (!ReferenceEquals(target, candidate))
            throw new ArgumentException("The binary chunk belongs to a different native WebView.", nameof(candidate));
    }
    internal void Expire() { Volatile.Write(ref expired, 1); bytes = default; }
}
