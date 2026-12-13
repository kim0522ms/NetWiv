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

[GeneratedComInterface, Guid("57d29cc3-c84f-42a0-b0e2-effbd5e179de")]
internal partial interface IEnvironmentOptions6
{
    [PreserveSig] int GetBrowserExtensionsEnabled(out int value);
    [PreserveSig] int SetBrowserExtensionsEnabled(int value);
}

[GeneratedComInterface, Guid("7c7ecf51-e918-5caf-853c-e9a2bcc27775")]
internal partial interface IEnvironmentOptions8
{
    [PreserveSig] int GetScrollBarStyle(out int value);
    [PreserveSig] int SetScrollBarStyle(int value);
}

[GeneratedComClass]
internal sealed partial class EnvironmentOptions(string? language, string? arguments, bool extensions = false, bool fluent = false) : IEnvironmentOptions, IEnvironmentOptions6, IEnvironmentOptions8
{
    private string? _arguments = arguments;
    private string? _language = language;
    // CORE_WEBVIEW_TARGET_PRODUCT_VERSION from the pinned SDK's
    // WebView2EnvironmentOptions.h. The loader rejects a null target version.
    private string? _version = "141.0.3537.50";
    private int _signOn;
    private int _extensions = extensions ? 1 : 0, _scrollbars = fluent ? 1 : 0;
    internal bool ExtensionsRead { get; private set; }
    internal bool ScrollbarsRead { get; private set; }
    public int GetBrowserExtensionsEnabled(out int value) { ExtensionsRead = true; value = _extensions; return 0; }
    public int SetBrowserExtensionsEnabled(int value) { _extensions = value; return 0; }
    public int GetScrollBarStyle(out int value) { ScrollbarsRead = true; value = _scrollbars; return 0; }
    public int SetScrollBarStyle(int value) { _scrollbars = value; return 0; }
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
