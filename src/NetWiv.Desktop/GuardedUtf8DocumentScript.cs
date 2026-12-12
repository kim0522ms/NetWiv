namespace NetWiv.Desktop;

/// <summary>Optional backend path for framework-generated, nonce-guarded UTF8 scripts.
/// Completion must wait until native evaluation has finished, including cancellation/error cleanup.
/// The backend must validate the exact target and retain its normal UI/native admission checks.</summary>
public interface IGuardedUtf8DocumentHost
{
    ValueTask EvaluateDocumentAsync(GuardedUtf8DocumentScript script);
}

/// <summary>A read-only borrow of a framework-generated script, bound to one exact native WebView.
/// Only the core can construct it. Script bytes are stable until the backend's returned operation
/// completes; neither the script nor its memory may be retained afterward. The core then clears and
/// may reuse the storage. The captured native document-start nonce guard must execute unchanged.</summary>
public sealed class GuardedUtf8DocumentScript
{
    private readonly IWebViewHost target;
    private ReadOnlyMemory<byte> script;
    private int expired;
    internal GuardedUtf8DocumentScript(IWebViewHost target, string documentNonce, ReadOnlyMemory<byte> script)
        => (this.target, DocumentNonce, this.script) = (target, documentNonce, script);
    public string DocumentNonce { get; }
    public ReadOnlyMemory<byte> Script
    {
        get { ObjectDisposedException.ThrowIf(Volatile.Read(ref expired) != 0, this); return script; }
    }
    public void ValidateTarget(IWebViewHost candidate)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref expired) != 0, this);
        if (!ReferenceEquals(target, candidate))
            throw new ArgumentException("The guarded script belongs to a different native WebView.", nameof(candidate));
    }
    internal void Expire() { Volatile.Write(ref expired, 1); script = default; }
}
