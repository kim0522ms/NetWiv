using System.Runtime.InteropServices;
using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow
{
    private ICompositionController3? _composition;
    private CompositionCompletedHandler? _compositionHandler;
    private CursorChangedHandler? _cursorHandler;
    private EventRegistrationToken _cursorToken;
    private nint _compositionDevice, _compositionTarget, _compositionVisual;
    private bool _trackingMouse;
    private readonly HashSet<uint> _capturedPointers = [];
    private int _nativeInputDepth;
    private bool _inputCleanupQueued;

    private async Task CreateCompositionAsync()
    {
        if (_environment is not IEnvironment3 environment) throw new NotSupportedException("Composition hosting requires WebView2 composition environment support.");
        var ready = new TaskCompletionSource<ICompositionController>(TaskCreationOptions.RunContinuationsAsynchronously);
        _compositionHandler = new CompositionCompletedHandler((error, value) => Complete(ready, error, value));
        NativeMethods.Check(environment.CreateCompositionController(Handle, _compositionHandler));
        _controllerStarted = true;
        ICompositionController composition = await ready.Task;
        _compositionHandler = null;
        // Both interfaces share one unique ComObject owner. Teardown releases _controller once.
        try { _controller = (ICoreWebView2Controller)composition; }
        catch { Release(composition); throw; }
        _composition = composition as ICompositionController3
            ?? throw new NotSupportedException("Composition hosting requires WebView2 composition drag support.");
        if (_controller is not ICoreWebView2Controller4)
            throw new NotSupportedException("Composition hosting requires WebView2 external drop control.");
    }

    private void InitializeComposition()
    {
        if (_composition is null) return;
        NativeMethods.Check(NativeMethods.DCompositionCreateDevice2(0, new Guid("C37EA93A-E7AA-450D-B16F-9746CB0407F3"), out _compositionDevice));
        _compositionTarget = CompositionAbi.CreateTarget(_compositionDevice, Handle);
        _compositionVisual = CompositionAbi.CreateVisual(_compositionDevice);
        CompositionAbi.SetRoot(_compositionTarget, _compositionVisual);
        NativeMethods.Check(_composition.SetRootVisualTarget(_compositionVisual));
        CompositionAbi.Commit(_compositionDevice);
        _cursorHandler = new CursorChangedHandler(() => InputCallback(() =>
        {
            if (_closed) return;
            if (ConfiguredCursorOwner() is null && NativeMethods.GetCursorPos(out Point point) && NativeMethods.WindowFromPoint(point) == Handle)
                SetBrowserCursor();
        }));
        NativeMethods.Check(_composition.AddCursorChanged(_cursorHandler, out _cursorToken));
        _externalDrop = _webOptions.ExternalDrop;
        RegisterFileDrop();
    }

    private void DetachComposition(Action<Action> cleanup)
    {
        cleanup(RevokeCompositionInput);
        cleanup(DisconnectAutomation);
        if (_dropRegistered)
        {
            _dropRegistered = false;
            cleanup(() => NativeMethods.Check(NativeMethods.RevokeDragDrop(Handle)));
        }
        if (_composition is { } composition)
        {
            if (_cursorToken.Value != 0) cleanup(() => NativeMethods.Check(composition.RemoveCursorChanged(_cursorToken)));
            cleanup(() => NativeMethods.Check(composition.SetRootVisualTarget(0)));
        }
        if (_compositionTarget != 0) cleanup(() => CompositionAbi.SetRoot(_compositionTarget, 0));
        if (_compositionDevice != 0) cleanup(() => CompositionAbi.Commit(_compositionDevice));
    }

    private void ReleaseComposition()
    {
        _composition = null; _cursorHandler = null; _dropTarget = null;
        CompositionAbi.Release(ref _compositionVisual);
        CompositionAbi.Release(ref _compositionTarget);
        CompositionAbi.Release(ref _compositionDevice);
    }

    private void RevokeCompositionInput()
    {
        if (_composition is null) return;
        _nativeInputDepth++;
        try { RevokeCompositionInputCore(); }
        finally { ExitNativeInput(); }
    }

    private void RevokeCompositionInputCore()
    {
        Exception? failure = null;
        void Reset(Action action) { try { action(); } catch (Exception error) { failure ??= error; } }
        Reset(RevokeFileDrag);
        if (_composition is { } composition)
        {
            if (NativeMethods.GetCapture() == Handle) NativeMethods.ReleaseCapture();
            foreach (uint id in _capturedPointers.ToArray()) NativeMethods.ReleasePointerCapture(id);
            _capturedPointers.Clear();
            _trackingMouse = false;
            Reset(() => NativeMethods.Check(composition.SendMouseInput(0x2a3, 0, 0, default)));
        }
        if (failure is not null) _backend.Fail(failure);
    }

    private bool CompositionMessage(uint message, nuint wParam, nint lParam, out nint result)
    {
        if (_composition is null) { result = 0; return false; }
        _nativeInputDepth++;
        try { return CompositionMessageCore(message, wParam, lParam, out result); }
        finally { ExitNativeInput(); }
    }

    private bool CompositionMessageCore(uint message, nuint wParam, nint lParam, out nint result)
    {
        result = 0;
        if (_composition is null || _closed) return false;
        if (message == 0x003d && lParam == -25)
        {
            result = GetCompositionAutomationProvider(wParam, lParam);
            return true;
        }
        if (message == 0x0020 && (lParam.ToInt64() & 0xffff) == 1 && ConfiguredCursorOwner() is null)
        { SetBrowserCursor(); result = 1; return true; }
        if (message == 0x0008 && !OwnsBrowserFocus((nint)wParam)) RevokeCompositionInput();
        if (message is >= 0x0245 and <= 0x0247 or 0x0249 or 0x024a or 0x024b or 0x024c)
        {
            ForwardPointer(message, (uint)(wParam & 0xffff));
            if (message == 0x024b) result = 1;
            return true;
        }
        if (message is not (>= 0x0200 and <= 0x020e) and not 0x02a3) return false;
        Point point = new() { X = unchecked((short)(lParam.ToInt64() & 0xffff)), Y = unchecked((short)((lParam.ToInt64() >> 16) & 0xffff)) };
        uint data = 0;
        if (message is 0x020a or 0x020e)
        {
            NativeMethods.Check(NativeMethods.ScreenToClient(Handle, ref point));
            data = unchecked((uint)(short)((wParam >> 16) & 0xffff));
        }
        else if (message is 0x020b or 0x020c or 0x020d) data = (uint)((wParam >> 16) & 0xffff);
        if (message == 0x0200 && !_trackingMouse)
        {
            var tracking = new TrackMouse { Size = (uint)Marshal.SizeOf<TrackMouse>(), Flags = 2, Window = Handle };
            NativeMethods.Check(NativeMethods.TrackMouseEvent(ref tracking)); _trackingMouse = true;
        }
        if (message is 0x0201 or 0x0203 or 0x0204 or 0x0206 or 0x0207 or 0x0209 or 0x020b or 0x020d)
        { FocusCompositionInput(); NativeMethods.SetCapture(Handle); }
        if ((message is 0x0202 or 0x0205 or 0x0208 or 0x020c) && (wParam & 0x73) == 0 && NativeMethods.GetCapture() == Handle) NativeMethods.ReleaseCapture();
        if (message == 0x02a3) { _trackingMouse = false; point = default; }
        NativeMethods.Check(_composition.SendMouseInput(message, message == 0x02a3 ? 0 : (uint)(wParam & 0x7f), data, point));
        return true;
    }

    private void SetBrowserCursor()
    {
        NativeMethods.Check(_composition!.GetCursor(out nint cursor));
        // The browser owns this handle; use it immediately and never cache it.
        NativeMethods.SetCursor(cursor);
    }

    private bool OwnsBrowserFocus(nint focused)
    {
        for (int count = 0; focused != 0 && count < 64; count++, focused = NativeMethods.GetParent(focused))
            if (Windows.TryGetValue(focused, out WindowsWindow? owner)) return ReferenceEquals(owner, this);
        return false;
    }

    private void FocusCompositionInput()
    {
        if (!CanEnterBrowserFocus) return;
        if (OwnsBrowserFocus(NativeMethods.GetFocus())) return;
        FocusNative(activate: false, bestEffort: true);
    }

    private void ExitNativeInput()
    {
        _nativeInputDepth--;
        if (_nativeInputDepth == 0 && _closed && !_nativeDestroyed && !_inputCleanupQueued)
        {
            _inputCleanupQueued = true;
            _backend.PostNativeContinuation(() => { _inputCleanupQueued = false; CompleteDestroy(); });
        }
    }
}
