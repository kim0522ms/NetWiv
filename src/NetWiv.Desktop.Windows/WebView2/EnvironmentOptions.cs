using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Windows.WebView2;

[GeneratedComInterface, Guid("2fde08a8-1e9a-4766-8c05-95a9ceb9d1c5")]
internal partial interface IEnvironmentOptions
{
    [PreserveSig] int GetAdditionalBrowserArguments(out nint value);
    [PreserveSig] int SetAdditionalBrowserArguments(nint value);
    [PreserveSig] int GetLanguage(out nint value);
    [PreserveSig] int SetLanguage(nint value);
    [PreserveSig] int GetTargetCompatibleBrowserVersion(out nint value);
    [PreserveSig] int SetTargetCompatibleBrowserVersion(nint value);
    [PreserveSig] int GetAllowSingleSignOn(out int value);
    [PreserveSig] int SetAllowSingleSignOn(int value);
}

[GeneratedComClass]
internal sealed partial class EnvironmentOptions(string? language, string? arguments) : IEnvironmentOptions
{
    private string? _arguments = arguments;
    private string? _language = language;
    // CORE_WEBVIEW_TARGET_PRODUCT_VERSION from the pinned SDK's
    // WebView2EnvironmentOptions.h. The loader rejects a null target version.
    private string? _version = "141.0.3537.50";
    private int _signOn;
    private static int Copy(string? source, out nint value)
    {
        value = 0;
        try { if (source is not null) value = Marshal.StringToCoTaskMemUni(source); return 0; }
        catch (Exception error) { return Marshal.GetHRForException(error); }
    }
    public int GetAdditionalBrowserArguments(out nint value) => Copy(_arguments, out value);
    public int SetAdditionalBrowserArguments(nint value) { _arguments = Marshal.PtrToStringUni(value); return 0; }
    public int GetLanguage(out nint value) => Copy(_language, out value);
    public int SetLanguage(nint value) { _language = Marshal.PtrToStringUni(value); return 0; }
    public int GetTargetCompatibleBrowserVersion(out nint value) => Copy(_version, out value);
    public int SetTargetCompatibleBrowserVersion(nint value) { _version = Marshal.PtrToStringUni(value); return 0; }
    public int GetAllowSingleSignOn(out int value) { value = _signOn; return 0; }
    public int SetAllowSingleSignOn(int value) { _signOn = value; return 0; }
}
