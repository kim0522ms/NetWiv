using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows.WebView2;

// Flattened extension slots from the pinned WebView2 SDK, ICoreWebView2_2 through _13.
// Unused COM parameters remain raw pointers so they do not create unowned managed wrappers.
[GeneratedComInterface, Guid("f75f09a8-667e-4983-88d6-c8773f315e84")]
internal partial interface IWebView13 : ICoreWebView2
{
    [PreserveSig] int AddWebResourceResponseReceived(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveWebResourceResponseReceived(EventRegistrationToken token);
    [PreserveSig] int NavigateWithWebResourceRequest(nint request);
    [PreserveSig] int AddDOMContentLoaded(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveDOMContentLoaded(EventRegistrationToken token);
    [PreserveSig] int GetCookieManager(out nint manager);
    [PreserveSig] int GetEnvironment([MarshalUsing(typeof(UniqueComInterfaceMarshaller<ICoreWebView2Environment>))] out ICoreWebView2Environment? environment);
    [PreserveSig] int TrySuspend(nint handler);
    [PreserveSig] int Resume();
    [PreserveSig] int GetIsSuspended(out int value);
    [PreserveSig] int SetVirtualHostNameToFolderMapping(nint host, nint folder, int access);
    [PreserveSig] int ClearVirtualHostNameToFolderMapping(nint host);
    [PreserveSig] int AddFrameCreated(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveFrameCreated(EventRegistrationToken token);
    [PreserveSig] int AddDownloadStarting(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveDownloadStarting(EventRegistrationToken token);
    [PreserveSig] int AddClientCertificateRequested(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveClientCertificateRequested(EventRegistrationToken token);
    [PreserveSig] int OpenTaskManagerWindow();
    [PreserveSig] int PrintToPdf(nint path, nint settings, nint handler);
    [PreserveSig] int AddIsMutedChanged(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveIsMutedChanged(EventRegistrationToken token);
    [PreserveSig] int GetIsMuted(out int value);
    [PreserveSig] int SetIsMuted(int value);
    [PreserveSig] int AddIsDocumentPlayingAudioChanged(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveIsDocumentPlayingAudioChanged(EventRegistrationToken token);
    [PreserveSig] int GetIsDocumentPlayingAudio(out int value);
    [PreserveSig] int AddIsDefaultDownloadDialogOpenChanged(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveIsDefaultDownloadDialogOpenChanged(EventRegistrationToken token);
    [PreserveSig] int GetIsDefaultDownloadDialogOpen(out int value);
    [PreserveSig] int OpenDefaultDownloadDialog();
    [PreserveSig] int CloseDefaultDownloadDialog();
    [PreserveSig] int GetDefaultDownloadDialogCornerAlignment(out int value);
    [PreserveSig] int SetDefaultDownloadDialogCornerAlignment(int value);
    [PreserveSig] int GetDefaultDownloadDialogMargin(out Point value);
    [PreserveSig] int SetDefaultDownloadDialogMargin(Point value);
    [PreserveSig] int AddBasicAuthenticationRequested(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveBasicAuthenticationRequested(EventRegistrationToken token);
    [PreserveSig] int CallDevToolsProtocolMethodForSession(nint session, nint method, nint parameters, nint handler);
    [PreserveSig] int AddContextMenuRequested(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveContextMenuRequested(EventRegistrationToken token);
    [PreserveSig] int AddStatusBarTextChanged(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveStatusBarTextChanged(EventRegistrationToken token);
    [PreserveSig] int GetStatusBarText(out nint value);
    [PreserveSig] int GetProfile([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IProfile>))] out IProfile? profile);
}

[GeneratedComInterface, Guid("79110ad3-cd5d-4373-8bc3-c60658f17a5f")]
internal partial interface IProfile
{
    [PreserveSig] int GetProfileName(out nint value);
    [PreserveSig] int GetIsInPrivateModeEnabled(out int value);
    [PreserveSig] int GetProfilePath(out nint value);
    [PreserveSig] int GetDefaultDownloadFolderPath(out nint value);
    [PreserveSig] int SetDefaultDownloadFolderPath(nint value);
    [PreserveSig] int GetPreferredColorScheme(out int value);
    [PreserveSig] int SetPreferredColorScheme(int value);
}

[GeneratedComInterface, Guid("fa740d4b-5eae-4344-a8ad-74be31925397")]
internal partial interface IProfile2 : IProfile
{
    [PreserveSig] int ClearBrowsingData(uint kinds, IClearBrowsingDataCompletedHandler handler);
    [PreserveSig] int ClearBrowsingDataInTimeRange(uint kinds, double start, double end, IClearBrowsingDataCompletedHandler handler);
    [PreserveSig] int ClearBrowsingDataAll(IClearBrowsingDataCompletedHandler handler);
}

[GeneratedComInterface, Guid("e9710a06-1d1d-49b2-8234-226f35846ae5")]
internal partial interface IClearBrowsingDataCompletedHandler { [PreserveSig] int Invoke(int errorCode); }

[GeneratedComClass]
internal sealed partial class ClearBrowsingDataCompletedHandler(Action<int> completed) : IClearBrowsingDataCompletedHandler
{
    public int Invoke(int errorCode) { using var execution = UiExecutionContext.Suppress(); completed(errorCode); return 0; }
}

// ICoreWebView2Profile3 through ICoreWebView2Profile7, through AddBrowserExtension.
[GeneratedComInterface, Guid("7b4c7906-a1aa-4cb4-b723-db09f813d541")]
internal partial interface IProfile7 : IProfile2
{
    [PreserveSig] int GetPreferredTrackingPreventionLevel(out int value);
    [PreserveSig] int SetPreferredTrackingPreventionLevel(int value);
    [PreserveSig] int SetPermissionState(int kind, nint origin, int state, nint handler);
    [PreserveSig] int GetNonDefaultPermissionSettings(nint handler);
    [PreserveSig] int GetCookieManager(out nint manager);
    [PreserveSig] int GetIsPasswordAutosaveEnabled(out int value);
    [PreserveSig] int SetIsPasswordAutosaveEnabled(int value);
    [PreserveSig] int GetIsGeneralAutofillEnabled(out int value);
    [PreserveSig] int SetIsGeneralAutofillEnabled(int value);
    [PreserveSig] int AddBrowserExtension([MarshalAs(UnmanagedType.LPWStr)] string folder, IAddExtensionHandler handler);
}

[GeneratedComInterface, Guid("df1aab27-82b9-4ab6-aae8-017a49398c14")]
internal partial interface IAddExtensionHandler { [PreserveSig] int Invoke(int errorCode, nint result); }

[GeneratedComClass]
internal sealed partial class AddExtensionHandler(Action<int, nint> completed) : IAddExtensionHandler
{
    public int Invoke(int errorCode, nint result)
    {
        using var execution = UiExecutionContext.Suppress();
        completed(errorCode, result);
        return 0;
    }
}
