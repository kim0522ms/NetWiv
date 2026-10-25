namespace NetWiv.Desktop.MacOS;

internal static class MacDocumentIdentity
{
    internal static string Check(Uri source, string nonce)
    {
        if (!Guid.TryParseExact(nonce, "N", out _)) throw new ArgumentException("Invalid document nonce.", nameof(nonce));
        var expected = source.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        if (expected.Length == 0 || expected.Any(character => character is '\'' or '\\' or '\r' or '\n'))
            throw new ArgumentException("Invalid native document origin.", nameof(source));
        // Window.origin is captured before page code executes. Location.origin
        // would retain the URL's origin when CSP gives the document an opaque one.
        // Native evaluation's top-level `this` is the actual Window receiver.
        // The writable globalThis binding can point at a guest-created object.
        return "this.__NETWIV_DOCUMENT_NONCE__==='" + nonce + "'&&" +
            "typeof this.__NETWIV_DOCUMENT_ORIGIN__==='string'&&" +
            "this.__NETWIV_DOCUMENT_ORIGIN__!=='null'&&" +
            "this.__NETWIV_DOCUMENT_ORIGIN__==='" + expected + "'";
    }
}
