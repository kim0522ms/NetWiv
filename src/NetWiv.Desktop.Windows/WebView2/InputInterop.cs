using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;

namespace NetWiv.Desktop.Windows.WebView2;

// Slots and identifiers follow the pinned WebView2 SDK 1.0.3537.50 header.
[GeneratedComInterface, Guid("f9614724-5d2b-41dc-aef7-73d62b51543b")]
internal partial interface ICoreWebView2Controller3 : ICoreWebView2Controller2
{
    [PreserveSig] int GetRasterizationScale(out double value);
    [PreserveSig] int SetRasterizationScale(double value);
    [PreserveSig] int GetShouldDetectMonitorScaleChanges(out int value);
    [PreserveSig] int SetShouldDetectMonitorScaleChanges(int value);
    [PreserveSig] int AddRasterizationScaleChanged(nint handler, out EventRegistrationToken token);
    [PreserveSig] int RemoveRasterizationScaleChanged(EventRegistrationToken token);
    [PreserveSig] int GetBoundsMode(out int value);
    [PreserveSig] int SetBoundsMode(int value);
}

[GeneratedComInterface, Guid("97d418d5-a426-4e49-a151-e1a10f327d9e")]
internal partial interface ICoreWebView2Controller4 : ICoreWebView2Controller3
{
    [PreserveSig] int GetAllowExternalDrop(out int value);
    [PreserveSig] int SetAllowExternalDrop(int value);
}

[GeneratedComInterface, Guid("05ea24bd-6452-4926-9014-4b82b498135d")]
internal partial interface IFocusChangedHandler
{
    [PreserveSig] int Invoke(nint sender, nint args);
}

[GeneratedComClass]
internal sealed partial class FocusChangedHandler(Func<int> callback) : IFocusChangedHandler
{
    public int Invoke(nint sender, nint args)
    {
        using var execution = UiExecutionContext.Suppress();
        return callback();
    }
}
