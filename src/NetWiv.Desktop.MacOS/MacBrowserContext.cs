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
        if (options.JavaScriptEnabled is not null || options.Context is { BrowserExtensionsEnabled: true } or { FluentScrollbars: true })
            throw new NotSupportedException("The requested browser policy requires WebView2.");
        if (options.ZoomHotkeysEnabled is not null || options.Context?.GeneralAutofillEnabled is not null)
            throw new NotSupportedException("WKWebView does not expose supported zoom-hotkey or general-autofill overrides.");
        if (!Enum.IsDefined(options.ExternalDrop)) throw new ArgumentOutOfRangeException(nameof(options.ExternalDrop));
        if (options.ProfileDirectory is not null)
            throw new NotSupportedException("WKWebView does not expose custom website-data directories. Use an OS-managed BrowserContext.");
        var key = options.Context ?? new BrowserContextOptions();
        if (key.Directory is not null)
            throw new NotSupportedException("WKWebView public APIs cannot place website data in a custom directory.");
        if (key.Language is not null)
            throw new NotSupportedException("WKWebView has no public per-context language override.");
        if (key.Proxy is { } proxy)
        {
            if (!OperatingSystem.IsMacOSVersionAtLeast(14))
                throw new PlatformNotSupportedException("WKWebsiteDataStore proxy configuration requires macOS 14 or later.");
            if (!proxy.IsAbsoluteUri || proxy.Scheme is not ("http" or "https" or "socks5") ||
                proxy.Host.Length == 0 || proxy.Port <= 0 || proxy.UserInfo.Length != 0 ||
                proxy.AbsolutePath is not ("" or "/") || proxy.Query.Length != 0 || proxy.Fragment.Length != 0)
                throw new ArgumentException("Use an HTTP CONNECT, HTTPS CONNECT or SOCKS5 proxy URI with a host and port.");
        }
        if (!key.Ephemeral && browserContexts.Keys.Any(active =>
            !active.Ephemeral && active.ProfileId == key.ProfileId && active.Proxy != key.Proxy))
            throw new InvalidOperationException("This WKWebView profile already uses a different proxy.");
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
        if (key.Proxy is { } server)
        {
            try
            {
                int kind = server.Scheme switch { "http" => 1, "https" => 2, _ => 3 };
                if (AppleNative.ContextProxy(native, server.IdnHost, server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), kind) == 0)
                    throw new InvalidOperationException("WKWebsiteDataStore did not accept the proxy.");
            }
            catch { AppleNative.ObjectRelease(native); throw; }
        }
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
