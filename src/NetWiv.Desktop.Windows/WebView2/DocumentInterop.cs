using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace NetWiv.Desktop.Windows.WebView2;

// GUIDs and vtable order verified against the pinned Microsoft WebView2 SDK header.
[GeneratedComInterface, Guid("9adbe429-f36d-432b-9ddc-f8881fbd76e3")]
internal partial interface INavigationStartingHandler { [PreserveSig] int Invoke(nint sender, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<INavigationStartingArgs>))] INavigationStartingArgs args); }
[GeneratedComInterface, Guid("364471e7-f2be-4910-bdba-d72077d51c4b")]
internal partial interface IContentLoadingHandler { [PreserveSig] int Invoke(nint sender, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IContentLoadingArgs>))] IContentLoadingArgs args); }
[GeneratedComInterface, Guid("d33a35bf-1c49-4f98-93ab-006e0533fe1c")]
internal partial interface INavigationCompletedHandler { [PreserveSig] int Invoke(nint sender, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<INavigationCompletedArgs>))] INavigationCompletedArgs args); }
[GeneratedComInterface, Guid("79e0aea4-990b-42d9-aa1d-0fcc2e5bc7f1")]
internal partial interface IProcessFailedHandler { [PreserveSig] int Invoke(nint sender, nint args); }
[GeneratedComInterface, Guid("d4c185fe-c81c-4989-97af-2d3fa7ab5651")]
internal partial interface INewWindowHandler { [PreserveSig] int Invoke(nint sender, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<INewWindowArgs>))] INewWindowArgs args); }
[GeneratedComInterface, Guid("5b495469-e119-438a-9b18-7604f25f2e49")]
internal partial interface INavigationStartingArgs
{
    [PreserveSig] int GetUri(out nint uri);
    [PreserveSig] int GetIsUserInitiated(out int value);
    [PreserveSig] int GetIsRedirected(out int value);
    [PreserveSig] int GetRequestHeaders(out nint headers);
    [PreserveSig] int GetCancel(out int value);
    [PreserveSig] int SetCancel(int value);
    [PreserveSig] int GetNavigationId(out ulong value);
}
[GeneratedComInterface, Guid("0c8a1275-9b6b-4901-87ad-70df25bafa6e")]
internal partial interface IContentLoadingArgs
{
    [PreserveSig] int GetIsErrorPage(out int value);
    [PreserveSig] int GetNavigationId(out ulong value);
}
[GeneratedComInterface, Guid("30d68b7d-20d9-4752-a9ca-ec8448fbb5c1")]
internal partial interface INavigationCompletedArgs
{
    [PreserveSig] int GetIsSuccess(out int value);
    [PreserveSig] int GetWebErrorStatus(out int value);
    [PreserveSig] int GetNavigationId(out ulong value);
}
[GeneratedComInterface, Guid("34acb11c-fc37-4418-9132-f9c21d1eafb9")]
internal partial interface INewWindowArgs
{
    [PreserveSig] int GetUri(out nint uri);
    [PreserveSig] int SetNewWindow(nint value);
    [PreserveSig] int GetNewWindow(out nint value);
    [PreserveSig] int SetHandled(int value);
}
[GeneratedComInterface, Guid("c10e7f7b-b585-46f0-a623-8befbf3e4ee0")]
internal partial interface IWebViewDeferral { [PreserveSig] int Complete(); }

[GeneratedComInterface, Guid("e562e4f0-d7fa-43ac-8d71-c05150499f00")]
internal partial interface ICoreWebView2Settings
{
    [PreserveSig] int GetScriptEnabled(out int value);
    [PreserveSig] int SetScriptEnabled(int value);
    [PreserveSig] int GetWebMessageEnabled(out int value);
    [PreserveSig] int SetWebMessageEnabled(int value);
    [PreserveSig] int GetScriptDialogsEnabled(out int value);
    [PreserveSig] int SetScriptDialogsEnabled(int value);
    [PreserveSig] int GetStatusBarEnabled(out int value);
    [PreserveSig] int SetStatusBarEnabled(int value);
    [PreserveSig] int GetDevToolsEnabled(out int value);
    [PreserveSig] int SetDevToolsEnabled(int value);
    [PreserveSig] int GetDefaultContextMenusEnabled(out int value);
    [PreserveSig] int SetDefaultContextMenusEnabled(int value);
    [PreserveSig] int GetHostObjectsAllowed(out int value);
    [PreserveSig] int SetHostObjectsAllowed(int value);
    [PreserveSig] int GetZoomControlEnabled(out int value);
    [PreserveSig] int SetZoomControlEnabled(int value);
    [PreserveSig] int GetBuiltInErrorPageEnabled(out int value);
    [PreserveSig] int SetBuiltInErrorPageEnabled(int value);
}

[GeneratedComClass]
internal sealed partial class NavigationStartingHandler(Func<nint, INavigationStartingArgs, int> callback) : INavigationStartingHandler
{ public int Invoke(nint sender, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<INavigationStartingArgs>))] INavigationStartingArgs args) { using var execution = UiExecutionContext.Suppress(); return callback(sender, args); } }
[GeneratedComClass]
internal sealed partial class ContentLoadingHandler(Func<nint, IContentLoadingArgs, int> callback) : IContentLoadingHandler
{ public int Invoke(nint sender, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IContentLoadingArgs>))] IContentLoadingArgs args) { using var execution = UiExecutionContext.Suppress(); return callback(sender, args); } }
[GeneratedComClass]
internal sealed partial class NavigationCompletedHandler(Func<nint, INavigationCompletedArgs, int> callback) : INavigationCompletedHandler
{ public int Invoke(nint sender, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<INavigationCompletedArgs>))] INavigationCompletedArgs args) { using var execution = UiExecutionContext.Suppress(); return callback(sender, args); } }
[GeneratedComClass]
internal sealed partial class ProcessFailedHandler(Func<int> callback) : IProcessFailedHandler
{ public int Invoke(nint sender, nint args) { using var execution = UiExecutionContext.Suppress(); return callback(); } }
[GeneratedComClass]
internal sealed partial class NewWindowHandler : INewWindowHandler
{ public int Invoke(nint sender, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<INewWindowArgs>))] INewWindowArgs args) { using var execution = UiExecutionContext.Suppress(); try { return args.SetHandled(1); } catch { return unchecked((int)0x80004005); } finally { ComOwnership.Release(args); } } }
