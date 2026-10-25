using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows.WebView2;

[GeneratedComInterface, Guid("41f3632b-5ef4-404f-ad82-2d606c5a9a21")]
internal partial interface IEnvironment2 : ICoreWebView2Environment
{
    [PreserveSig] int CreateWebResourceRequest(nint uri, nint method, nint data, nint headers, out nint request);
}
[GeneratedComInterface, Guid("80a22ae3-be7c-4ce2-afe1-5a50056cdeeb")]
internal partial interface IEnvironment3 : IEnvironment2
{
    [PreserveSig] int CreateCompositionController(nint parent, ICompositionCompletedHandler handler);
    [PreserveSig] int CreatePointerInfo(out nint value);
}
[GeneratedComInterface, Guid("20944379-6dcf-41d6-a0a0-abc0fc50de0d")]
internal partial interface IEnvironment4 : IEnvironment3
{
    [PreserveSig] int GetAutomationProviderForWindow(nint window, out nint value);
}
[GeneratedComInterface, Guid("319e423d-e0d7-4b8d-9254-ae9475de9b17")]
internal partial interface IEnvironment5 : IEnvironment4
{
    [PreserveSig] int AddBrowserProcessExited(IBrowserProcessExitedHandler handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveBrowserProcessExited(EventRegistrationToken token);
}
[GeneratedComInterface, Guid("fa504257-a216-4911-a860-fe8825712861")]
internal partial interface IBrowserProcessExitedHandler { [PreserveSig] int Invoke(nint environment, nint args); }
[GeneratedComClass]
internal sealed partial class BrowserProcessExitedHandler(Action callback) : IBrowserProcessExitedHandler
{
    public int Invoke(nint environment, nint args) { using var execution = UiExecutionContext.Suppress(); try { callback(); return 0; } catch { return unchecked((int)0x80004005); } }
}
