using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Windows.WebView2;

[GeneratedComInterface, Guid("c979903e-d4ca-4228-92eb-47ee3fa96eab")]
internal partial interface ICoreWebView2Controller2 : ICoreWebView2Controller
{
    [PreserveSig] int GetDefaultBackgroundColor(out WebViewColor value);
    [PreserveSig] int SetDefaultBackgroundColor(WebViewColor value);
}

[StructLayout(LayoutKind.Sequential)]
internal struct WebViewColor
{
    internal byte A;
    internal byte R;
    internal byte G;
    internal byte B;
}
