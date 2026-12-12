using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow
{
    private CompositionAutomation? _automation;
    private unsafe nint GetCompositionAutomationProvider(nuint wParam, nint lParam)
    {
        _automation ??= new CompositionAutomation(this);
        void* simple = ComInterfaceMarshaller<IAutomationSimple>.ConvertToUnmanaged(_automation);
        try { return NativeMethods.UiaReturnRawElementProvider(Handle, wParam, lParam, (nint)simple); }
        finally { ComInterfaceMarshaller<IAutomationSimple>.Free(simple); }
    }

    private unsafe void DisconnectAutomation()
    {
        if (_automation is not { } automation) return;
        _automation = null;
        void* simple = ComInterfaceMarshaller<IAutomationSimple>.ConvertToUnmanaged(automation);
        try { NativeMethods.Check(AutomationNative.UiaDisconnectProvider((nint)simple)); }
        finally { ComInterfaceMarshaller<IAutomationSimple>.Free(simple); }
    }

    [GeneratedComClass]
    private sealed unsafe partial class CompositionAutomation(WindowsWindow host) : IAutomationSimple, IAutomationFragment, IAutomationRoot, IAutomationHwndOverride
    {
        private static readonly Guid FragmentId = new("f7063da8-8359-439c-9297-bbc5299a7d87");
        private static readonly Guid SimpleId = new("d6dd68d1-86fd-4332-8666-9abedea2d24c");
        private static readonly Guid RootId = new("620ce2a5-ab8f-40a9-86cb-de3c75599b58");
        private int OnUi(Func<int> operation, bool identityOnly = false)
        {
            using var execution = UiExecutionContext.Suppress();
            int Execute()
            {
                if ((host._closed && !identityOnly) || host._composition is null) return unchecked((int)0x80040201);
                host._nativeInputDepth++;
                try { return operation(); }
                finally { host.ExitNativeInput(); }
            }
            try
            {
                if (host._backend.Dispatcher.CheckAccess()) return Execute();
                return host._backend.Dispatcher.InvokeSystemAsync(Execute).AsTask().GetAwaiter().GetResult();
            }
            catch (InvalidOperationException) { return unchecked((int)0x80040201); }
        }
        private int Provider(in Guid iid, out nint value)
        {
            value = 0;
            NativeMethods.Check(host._composition!.GetAutomationProvider(out nint unknown));
            try { return Marshal.QueryInterface(unknown, in iid, out value); }
            finally { if (unknown != 0) Marshal.Release(unknown); }
        }
        public int GetProviderOptions(out int value) { value = 2; return 0; }
        public int GetPatternProvider(int pattern, out nint value) { value = 0; return 0; }
        public int GetPropertyValue(int property, nint value)
        {
            if (value == 0) return unchecked((int)0x80004003);
            new Span<byte>((void*)value, 24).Clear();
            return OnUi(() =>
            {
                // The host is a native pane; the browser remains its own accessibility subtree.
                if (property is 30003 or 30020)
                { *(short*)value = 3; *(int*)(value + 8) = property == 30003 ? 50033 : unchecked((int)host.Handle); }
                return 0;
            });
        }
        public int GetHostRawElementProvider(out nint value)
        {
            nint result = 0; int hr = OnUi(() => AutomationNative.UiaHostProviderFromHwnd(host.Handle, out result), identityOnly: true); value = result; return hr;
        }
        public int Navigate(int direction, out nint value)
        {
            nint result = 0; int hr = OnUi(() => direction is 3 or 4 ? Provider(in FragmentId, out result) : 0); value = result; return hr;
        }
        public int GetRuntimeId(out nint value) { value = 0; return 0; }
        public int GetBoundingRectangle(out AutomationRect value)
        {
            AutomationRect rectangle = default;
            int hr = OnUi(() =>
            {
                NativeMethods.Check(NativeMethods.GetClientRect(host.Handle, out Rect bounds));
                Point origin = default; NativeMethods.Check(NativeMethods.ClientToScreen(host.Handle, ref origin));
                rectangle = new() { Left = origin.X, Top = origin.Y, Width = bounds.Right, Height = bounds.Bottom }; return 0;
            });
            value = rectangle; return hr;
        }
        public int GetEmbeddedFragmentRoots(out nint value) { value = 0; return 0; }
        public int SetFocus() => OnUi(() =>
        {
            if (!host.CanEnterBrowserFocus) return unchecked((int)0x80131509);
            host.FocusNative(activate: false, bestEffort: false);
            return 0;
        });
        public int GetFragmentRoot(out nint value)
        { value = (nint)ComInterfaceMarshaller<IAutomationRoot>.ConvertToUnmanaged(this); return 0; }
        public int ElementProviderFromPoint(double x, double y, out nint value)
        {
            nint result = 0;
            int hr = OnUi(() =>
            {
                int query = Provider(in RootId, out nint root);
                if (query < 0) return Provider(in FragmentId, out result);
                try { nint output = 0; int hr = ((delegate* unmanaged[Stdcall]<nint, double, double, nint*, int>)CompositionAbi.Slot(root, 3))(root, x, y, &output); result = output; return hr; }
                finally { Marshal.Release(root); }
            });
            value = result; return hr;
        }
        public int GetFocus(out nint value)
        {
            nint result = 0;
            int hr = OnUi(() =>
            {
                int query = Provider(in RootId, out nint root);
                if (query < 0) return Provider(in FragmentId, out result);
                try { nint output = 0; int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)CompositionAbi.Slot(root, 4))(root, &output); result = output; return hr; }
                finally { Marshal.Release(root); }
            });
            value = result; return hr;
        }
        public int GetOverrideProviderForHwnd(nint window, out nint value)
        {
            nint result = 0;
            int hr = OnUi(() =>
            {
                NativeMethods.Check(((IEnvironment4)host._environment!).GetAutomationProviderForWindow(window, out nint unknown));
                if (unknown == 0) return 0;
                try { return Marshal.QueryInterface(unknown, in SimpleId, out result); }
                finally { Marshal.Release(unknown); }
            });
            value = result; return hr;
        }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct AutomationRect { internal double Left, Top, Width, Height; }
[GeneratedComInterface, Guid("d6dd68d1-86fd-4332-8666-9abedea2d24c")]
internal partial interface IAutomationSimple
{
    [PreserveSig] int GetProviderOptions(out int value);
    [PreserveSig] int GetPatternProvider(int pattern, out nint value);
    [PreserveSig] int GetPropertyValue(int property, nint value);
    [PreserveSig] int GetHostRawElementProvider(out nint value);
}
[GeneratedComInterface, Guid("f7063da8-8359-439c-9297-bbc5299a7d87")]
internal partial interface IAutomationFragment
{
    [PreserveSig] int Navigate(int direction, out nint value);
    [PreserveSig] int GetRuntimeId(out nint value);
    [PreserveSig] int GetBoundingRectangle(out AutomationRect value);
    [PreserveSig] int GetEmbeddedFragmentRoots(out nint value);
    [PreserveSig] int SetFocus();
    [PreserveSig] int GetFragmentRoot(out nint value);
}
[GeneratedComInterface, Guid("620ce2a5-ab8f-40a9-86cb-de3c75599b58")]
internal partial interface IAutomationRoot
{
    [PreserveSig] int ElementProviderFromPoint(double x, double y, out nint value);
    [PreserveSig] int GetFocus(out nint value);
}
[GeneratedComInterface, Guid("1d5df27c-8947-4425-b8d9-79787bb460b8")]
internal partial interface IAutomationHwndOverride
{
    [PreserveSig] int GetOverrideProviderForHwnd(nint window, out nint value);
}
internal static partial class AutomationNative
{
    [LibraryImport("UIAutomationCore.dll")] internal static partial int UiaHostProviderFromHwnd(nint window, out nint provider);
    [LibraryImport("UIAutomationCore.dll")] internal static partial int UiaDisconnectProvider(nint provider);
}
