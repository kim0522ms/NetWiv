namespace NetWiv.Desktop;

/// <summary>An immutable framework-generated script containing its captured document-start nonce guard.
/// The exact native host identity is part of the target; only the core can construct these scripts.</summary>
public sealed class GuardedDocumentScript
{
    private readonly IWebViewHost target;
    internal GuardedDocumentScript(IWebViewHost target, string documentNonce, string guardedScript)
        => (this.target, DocumentNonce, Script) = (target, documentNonce, guardedScript);
    public string DocumentNonce { get; }
    public string Script { get; }
    public void ValidateTarget(IWebViewHost candidate)
    {
        if (!ReferenceEquals(target, candidate)) throw new ArgumentException("The guarded script belongs to a different native WebView.", nameof(candidate));
    }
}
