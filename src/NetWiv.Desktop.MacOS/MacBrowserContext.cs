using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace NetWiv.Desktop.MacOS;

public sealed partial class MacOSDesktopBackend
{
    private readonly Dictionary<BrowserContextOptions, MacBrowserContext> browserContexts = [];
    private readonly string? applicationId;
    public MacOSDesktopBackend(string? applicationId = null) => this.applicationId = applicationId;

    internal MacBrowserContext AcquireContext(WebViewOptions options)
    {
        if (options.ZoomHotkeysEnabled is not null || options.Context?.GeneralAutofillEnabled is not null)
            throw new NotSupportedException("WKWebView does not expose supported zoom-hotkey or general-autofill overrides.");
        if (options.ExternalDrop != ExternalDropMode.Browser)
            throw new NotSupportedException("The WKWebView backend currently supports browser-managed external drops only.");
        if (options.ProfileDirectory is not null)
            throw new NotSupportedException("WKWebView does not expose custom website-data directories. Use an OS-managed BrowserContext.");
        var key = options.Context ?? new BrowserContextOptions();
        if (key.Directory is not null)
            throw new NotSupportedException("WKWebView public APIs cannot place website data in a custom directory.");
        if (key.Language is not null)
            throw new NotSupportedException("WKWebView has no public per-context language override.");
        if (key.Proxy is not null)
            throw new NotSupportedException("This WKWebView baseline does not expose a supported per-context proxy configuration.");
        if (key.AdditionalBrowserArguments.Count != 0)
            throw new NotSupportedException("WKWebView does not accept arbitrary browser command-line arguments.");
        if (browserContexts.TryGetValue(key, out var existing)) { existing.References++; return existing; }
        var identifier = "";
        if (!key.Ephemeral)
        {
            if (!OperatingSystem.IsMacOSVersionAtLeast(14))
                throw new PlatformNotSupportedException("Named persistent WKWebView profiles require macOS 14 or later.");
            var nativeId = AppleNative.BundleIdentifier();
            string? bundle;
            try { bundle = Marshal.PtrToStringUTF8(nativeId); }
            finally { AppleNative.StringFree(nativeId); }
            var identity = applicationId ?? bundle;
            if (string.IsNullOrWhiteSpace(identity))
                throw new InvalidOperationException("Persistent WK profiles require an explicit application identity or an application bundle.");
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity + "\0" + key.ProfileId));
            identifier = new Guid(hash.AsSpan(0, 16)).ToString("D");
        }
        var native = AppleNative.ContextCreate(key.Ephemeral ? 1 : 0, identifier);
        if (native == 0) throw new InvalidOperationException("WKWebView browser context creation failed.");
        var context = new MacBrowserContext(key, native) { References = 1 };
        browserContexts.Add(key, context);
        return context;
    }

    internal void ReleaseContext(MacBrowserContext context)
    {
        if (--context.References != 0) return;
        browserContexts.Remove(context.Options);
        AppleNative.ObjectRelease(context.Native);
    }
}

internal sealed class MacBrowserContext(BrowserContextOptions options, nint native)
{
    internal BrowserContextOptions Options { get; } = options;
    internal nint Native { get; } = native;
    internal int References;
}
