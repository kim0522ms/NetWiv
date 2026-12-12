using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows.WebView2;

[GeneratedComInterface, Guid("ee9a0f68-f46c-4e32-ac23-ef8cac224d2a")]
internal partial interface ISettings2 : ICoreWebView2Settings
{
    [PreserveSig] int GetUserAgent(out nint value);
    [PreserveSig] int SetUserAgent([MarshalAs(UnmanagedType.LPWStr)] string value);
}

// Pinned SDK slots for _14, _15 and _16 following the _13 projection.
[GeneratedComInterface, Guid("0eb34dc9-9f91-41e1-8639-95cd5943906b")]
internal partial interface IWebView16 : IWebView13
{
    [PreserveSig] int AddServerCertificateErrorDetected(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveServerCertificateErrorDetected(EventRegistrationToken token);
    [PreserveSig] int ClearServerCertificateErrorActions(nint handler);
    [PreserveSig] int AddFaviconChanged(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveFaviconChanged(EventRegistrationToken token);
    [PreserveSig] int GetFaviconUri(out nint value);
    [PreserveSig] int GetFavicon(int format, nint handler);
    [PreserveSig] int Print(nint settings, nint handler);
    [PreserveSig] int ShowPrintUI(int dialogKind);
    [PreserveSig] int PrintToPdfStream(nint settings, nint handler);
}
