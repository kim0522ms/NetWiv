using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows.WebView2;

[GeneratedComInterface, Guid("702e75d4-fd44-434d-9d70-1a68a6b1192a")]
internal partial interface IWebView17 : IWebView16
{
    [PreserveSig] int PostSharedBufferToScript(ISharedBuffer buffer, int access, [MarshalAs(UnmanagedType.LPWStr)] string data);
}

// Slots from Environment6 through Environment12 in the pinned WebView2 SDK.
[GeneratedComInterface, Guid("f503db9b-739f-48dd-b151-fdfcf253f54e")]
internal partial interface IEnvironment12 : IEnvironment5
{
    [PreserveSig] int CreatePrintSettings(out nint settings);
    [PreserveSig] int GetUserDataFolder(out nint path);
    [PreserveSig] int AddProcessInfosChanged(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveProcessInfosChanged(EventRegistrationToken token);
    [PreserveSig] int GetProcessInfos(out nint infos);
    [PreserveSig] int CreateContextMenuItem(nint label, nint stream, int kind, out nint item);
    [PreserveSig] int CreateControllerOptions(out nint options);
    [PreserveSig] int CreateControllerWithOptions(nint parent, nint options, nint handler);
    [PreserveSig] int CreateCompositionControllerWithOptions(nint parent, nint options, nint handler);
    [PreserveSig] int GetFailureReportFolderPath(out nint path);
    [PreserveSig] int CreateSharedBuffer(ulong size, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ISharedBuffer>))] out ISharedBuffer buffer);
}

[GeneratedComInterface, Guid("B747A495-0C6F-449E-97B8-2F81E9D6AB43")]
internal partial interface ISharedBuffer
{
    [PreserveSig] int GetSize(out ulong size);
    [PreserveSig] int GetBuffer(out nint bytes);
    [PreserveSig] int OpenStream(out nint stream);
    [PreserveSig] int GetFileMappingHandle(out nint handle);
    [PreserveSig] int Close();
}
