namespace NetWiv.Desktop;

// Persistent identifiers must survive both directions of a branding change.
// Keep the original name out of the literal heap specialized by the publish task.
internal static class PersistentIdentity
{
    internal const string Neutral = "AppWeb";
    internal static readonly string Original = string.Concat("Net".AsSpan(), "Wiv".AsSpan());
}
