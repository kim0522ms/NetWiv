using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed class LinuxBrowserContext
{
    // WebKitGTK forwards languages to process-global storage and every network process.
    // It cannot safely represent independent per-context languages or restore the default.
    private static readonly object languageGate = new();
    private static bool languageChosen;
    private static string? processLanguage;
    private readonly LinuxDesktopBackend backend;
    private readonly Dictionary<nint, LinuxWindow> views = [];
    private readonly FileStream? profileLock, alternateLock;
    private readonly BrowserContextOptions key;
    internal nint Handle { get; private set; }
    internal unsafe LinuxBrowserContext(LinuxDesktopBackend backend, BrowserContextOptions key)
    {
        this.backend = backend; this.key = key;
        var language = NormalizeLanguage(key.Language);
        lock (languageGate)
        {
            if (languageChosen && !string.Equals(processLanguage, language, StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("WebKitGTK supports one browser language per process. All contexts must use the same Language, including null for the engine default.");
            nint registrationRoot = 0;
            var rootRegistered = false;
            try
            {
                if (key.Ephemeral) Handle = Native.webkit_web_context_new_ephemeral();
                else
                {
                    var directory = System.IO.Path.Combine(key.Directory!, key.ProfileId);
                    Directory.CreateDirectory(directory);
                    profileLock = new FileStream(System.IO.Path.Combine(directory, "." + PersistentIdentity.Original.ToLowerInvariant() + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    alternateLock = new FileStream(System.IO.Path.Combine(directory, ".appweb.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    try
                    {
                        var manager = BrowserNative.CreateManager(System.IO.Path.Combine(directory, "data"), System.IO.Path.Combine(directory, "cache"));
                        try { Handle = BrowserNative.webkit_web_context_new_with_website_data_manager(manager); }
                        finally { Native.g_object_unref(manager); }
                        if (Handle == 0) throw new InvalidOperationException("WebKit could not create a persistent browser context.");
                        BrowserNative.webkit_cookie_manager_set_persistent_storage(BrowserNative.webkit_web_context_get_cookie_manager(Handle), System.IO.Path.Combine(directory, "cookies.sqlite"), 1);
                    }
                    catch { profileLock.Dispose(); throw; }
                }
                if (Handle == 0) { profileLock?.Dispose(); throw new InvalidOperationException("WebKit could not create a browser context."); }
                registrationRoot = LinuxWindow.CreateRoot(this);
                Native.webkit_web_context_register_uri_scheme(Handle, "netwiv", (nint)(delegate* unmanaged[Cdecl]<nint, nint, void>)&Resource,
                    registrationRoot, (nint)(delegate* unmanaged[Cdecl]<nint, void>)&Released);
                rootRegistered = true;
                var security = Native.webkit_web_context_get_security_manager(Handle);
                Native.webkit_security_manager_register_uri_scheme_as_secure(security, "netwiv");
                Native.webkit_security_manager_register_uri_scheme_as_cors_enabled(security, "netwiv");
                if (key.Proxy is { } proxy)
                {
                    var settings = BrowserNative.webkit_network_proxy_settings_new(proxy.AbsoluteUri, 0);
                    try { BrowserNative.webkit_website_data_manager_set_network_proxy_settings(BrowserNative.webkit_web_context_get_website_data_manager(Handle), 2, settings); }
                    finally { BrowserNative.webkit_network_proxy_settings_free(settings); }
                }
                if (key.Language is { } configuredLanguage)
                {
                    var utf8 = Marshal.StringToCoTaskMemUTF8(configuredLanguage);
                    try
                    {
                        var list = stackalloc nint[] { utf8, 0 };
                        BrowserNative.webkit_web_context_set_preferred_languages(Handle, (nint)list);
                        // The setter irreversibly changes WebKit's process-global storage.
                        // Publish immediately; no later cleanup failure may admit another language.
                        processLanguage = language;
                        languageChosen = true;
                    }
                    finally { Marshal.FreeCoTaskMem(utf8); }
                }
                else { processLanguage = null; languageChosen = true; }
            }
            catch
            {
                var context = Handle;
                Handle = 0;
                // After registration the native destroy notifier owns the GC root.
                if (context != 0) Native.g_object_unref(context);
                if (registrationRoot != 0 && !rootRegistered) LinuxWindow.FreeRoot(registrationRoot);
                alternateLock?.Dispose();
                profileLock?.Dispose();
                throw;
            }
        }
    }

    private static string? NormalizeLanguage(string? language)
    {
        if (language is null) return null;
        if (string.IsNullOrWhiteSpace(language)) throw new ArgumentException("A browser language must be nonempty.", nameof(language));
        return language.Equals("C", StringComparison.OrdinalIgnoreCase) || language.Equals("POSIX", StringComparison.OrdinalIgnoreCase)
            ? "en-US" : language.Replace('_', '-');
    }

    internal void Add(nint view, LinuxWindow host) => views.Add(view, host);
    internal void Remove(nint view)
    {
        views.Remove(view);
        if (views.Count != 0 || Handle == 0) return;
        var context = Handle; Handle = 0;
        backend.ReleaseContext(key, this);
        Native.g_object_unref(context);
    }
    internal void ReleaseUnattached()
    {
        if (views.Count == 0 && Handle != 0) Remove(0);
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Resource(nint request, nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var owner = (LinuxBrowserContext)GCHandle.FromIntPtr(data).Target!;
        try
        {
            if (owner.views.TryGetValue(Native.webkit_uri_scheme_request_get_web_view(request), out var host)) LinuxWindow.DispatchResource(host, request);
            else LinuxWindow.FinishResource(request, new ResourceResponse(410, "text/plain", ReadOnlyMemory<byte>.Empty));
        }
        catch (Exception error) { owner.backend.Fail(error); }
    }
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Released(nint data)
    {
        using var scope = UiExecutionContext.Suppress();
        var owner = (LinuxBrowserContext)GCHandle.FromIntPtr(data).Target!;
        owner.alternateLock?.Dispose();
        owner.profileLock?.Dispose();
        LinuxWindow.FreeRoot(data);
    }
}
internal static partial class BrowserNative
{
    private const string WebKit = "libwebkit2gtk-4.1.so.0";
    [LibraryImport(WebKit)] internal static partial nint webkit_web_context_get_cookie_manager(nint context);
    [LibraryImport(WebKit, StringMarshalling = StringMarshalling.Utf8)] internal static partial void webkit_cookie_manager_set_persistent_storage(nint manager, string filename, int storage);
    [StructLayout(LayoutKind.Sequential)] private struct GValue { internal nuint Type; internal ulong First, Second; }
    internal static unsafe nint CreateManager(string data, string cache)
    {
        var values = stackalloc GValue[2];
        values[0] = default; values[1] = default;
        var first = Marshal.StringToCoTaskMemUTF8("base-data-directory");
        var second = Marshal.StringToCoTaskMemUTF8("base-cache-directory");
        g_value_init((nint)(&values[0]), 64); g_value_init((nint)(&values[1]), 64); // G_TYPE_STRING
        try
        {
            g_value_set_string((nint)(&values[0]), data); g_value_set_string((nint)(&values[1]), cache);
            var names = stackalloc nint[] { first, second };
            return g_object_new_with_properties(webkit_website_data_manager_get_type(), 2, (nint)names, (nint)values);
        }
        finally
        {
            g_value_unset((nint)(&values[0])); g_value_unset((nint)(&values[1]));
            Marshal.FreeCoTaskMem(first); Marshal.FreeCoTaskMem(second);
        }
    }
    [LibraryImport(WebKit)] internal static partial nuint webkit_website_data_manager_get_type();
    [LibraryImport(WebKit)] internal static partial nint webkit_web_context_new_with_website_data_manager(nint manager);
    [LibraryImport(WebKit)] internal static partial void webkit_web_context_set_preferred_languages(nint context, nint languages);
    [LibraryImport(WebKit)] internal static partial nint webkit_web_context_get_website_data_manager(nint context);
    [LibraryImport(WebKit, StringMarshalling = StringMarshalling.Utf8)] internal static partial nint webkit_network_proxy_settings_new(string proxy, nint ignoreHosts);
    [LibraryImport(WebKit)] internal static partial void webkit_network_proxy_settings_free(nint settings);
    [LibraryImport(WebKit)] internal static partial void webkit_website_data_manager_set_network_proxy_settings(nint manager, int mode, nint settings);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_value_init(nint value, nuint type);
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)] private static partial void g_value_set_string(nint value, string text);
    [LibraryImport("libgobject-2.0.so.0")] private static partial void g_value_unset(nint value);
    [LibraryImport("libgobject-2.0.so.0")] private static partial nint g_object_new_with_properties(nuint type, uint count, nint names, nint values);
}
