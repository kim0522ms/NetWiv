using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows.WebView2;

// Public WebView2 1.0.3537.50 interfaces. All pointer parameters below are borrowed
// for the duration of the native call; retained imported owners use unique wrappers.
[GeneratedComInterface, Guid("3df9b733-b9ae-4a15-86b4-eb9ee9826469")]
internal partial interface ICompositionController
{
    [PreserveSig] int GetRootVisualTarget(out nint target);
    [PreserveSig] int SetRootVisualTarget(nint target);
    [PreserveSig] int SendMouseInput(uint kind, uint keys, uint data, Point point);
    [PreserveSig] int SendPointerInput(uint kind, nint info);
    [PreserveSig] int GetCursor(out nint cursor);
    [PreserveSig] int GetSystemCursorId(out uint id);
    [PreserveSig] int AddCursorChanged(ICursorChangedHandler handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveCursorChanged(EventRegistrationToken token);
}
[GeneratedComInterface, Guid("0b6a3d24-49cb-4806-ba20-b5e0734a7b26")]
internal partial interface ICompositionController2 : ICompositionController
{
    [PreserveSig] int GetAutomationProvider(out nint provider);
}
[GeneratedComInterface, Guid("9570570e-4d76-4361-9ee1-f04d0dbdfb1e")]
internal partial interface ICompositionController3 : ICompositionController2
{
    [PreserveSig] int DragEnter(nint data, uint keys, Point point, ref uint effect);
    [PreserveSig] int DragLeave();
    [PreserveSig] int DragOver(uint keys, Point point, ref uint effect);
    [PreserveSig] int Drop(nint data, uint keys, Point point, ref uint effect);
}
[GeneratedComInterface, Guid("02fab84b-1428-4fb7-ad45-1b2e64736184")]
internal partial interface ICompositionCompletedHandler
{
    [PreserveSig] int Invoke(int error, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ICompositionController>))] ICompositionController? controller);
}
[GeneratedComClass]
internal sealed partial class CompositionCompletedHandler(Func<int, ICompositionController?, int> callback) : ICompositionCompletedHandler
{
    public int Invoke(int error, ICompositionController? controller)
    {
        using var execution = UiExecutionContext.Suppress();
        return callback(error, controller);
    }
}

[GeneratedComInterface, Guid("9da43ccc-26e1-4dad-b56c-d8961c94c571")]
internal partial interface ICursorChangedHandler { [PreserveSig] int Invoke(nint sender, nint args); }
[GeneratedComClass]
internal sealed partial class CursorChangedHandler(Func<int> callback) : ICursorChangedHandler
{
    public int Invoke(nint sender, nint args) { using var execution = UiExecutionContext.Suppress(); return callback(); }
}
