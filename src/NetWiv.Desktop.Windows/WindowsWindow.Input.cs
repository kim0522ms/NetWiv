using NetWiv.Desktop.Windows.Interop;
using NetWiv.Desktop.Windows.WebView2;

namespace NetWiv.Desktop.Windows;

internal sealed partial class WindowsWindow : IWebViewInputHost
{
    private FocusChangedHandler? _gotFocusHandler, _lostFocusHandler;
    private EventRegistrationToken _gotFocusToken, _lostFocusToken;

    public WebViewInputCapabilities InputCapabilities => WebViewInputCapabilities.Focus
        | WebViewInputCapabilities.FocusTraversal | WebViewInputCapabilities.FocusEvents
        | (_controller is ICoreWebView2Controller4 ? WebViewInputCapabilities.DisableExternalDrop : 0)
        | (_composition is not null ? WebViewInputCapabilities.NativeFileDrop : 0);

    private void InitializeInput()
    {
        if (!Enum.IsDefined(_webOptions.ExternalDrop)) throw new ArgumentOutOfRangeException(nameof(_webOptions.ExternalDrop));
        if (_controller is ICoreWebView2Controller4 || _webOptions.ExternalDrop != ExternalDropMode.Browser)
            SetExternalDropNative(_webOptions.ExternalDrop);
        _gotFocusHandler = new FocusChangedHandler(() => CaptureFocus(true));
        _lostFocusHandler = new FocusChangedHandler(() => CaptureFocus(false));
        NativeMethods.Check(_controller!.AddGotFocus(_gotFocusHandler, out _gotFocusToken));
        NativeMethods.Check(_controller.AddLostFocus(_lostFocusHandler, out _lostFocusToken));
    }

    private int CaptureFocus(bool focused) => Guard(() =>
    {
        if (_closed || _backend.IsStopping) return;
        _callbacks.WebViewFocusChanged?.Invoke(new WebViewFocusChangedEvent(focused));
    });

    public ValueTask FocusAsync(WebViewFocusDirection direction) => OnUi(() =>
    {
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        FocusNative(activate: false, bestEffort: false, direction);
    });

    public ValueTask SetExternalDropModeAsync(ExternalDropMode mode) => OnUi(() => SetExternalDropNative(mode));

    private void SetExternalDropNative(ExternalDropMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (mode == ExternalDropMode.NativeFiles && _composition is null)
            throw new NotSupportedException("Select composition hosting when creating the backend, or create an Automatic view with NativeFiles. A windowed WebView cannot change its hosting model.");
        if (_controller is not ICoreWebView2Controller4 controller)
            throw new NotSupportedException("This WebView2 runtime cannot control external drops.");
        UiExecutionGuard execution = UiExecutionContext.Capture();
        _nativeInputDepth++;
        try
        {
            RevokeFileDrag();
            execution.Validate(); ThrowIfClosed();
            NativeMethods.Check(controller.SetAllowExternalDrop(mode == ExternalDropMode.Browser ? 1 : 0));
            _externalDrop = mode;
        }
        finally { ExitNativeInput(); }
    }

    private void DetachInput(Action<Action> cleanup)
    {
        if (_controller is not { } controller) return;
        if (_gotFocusToken.Value != 0) cleanup(() => NativeMethods.Check(controller.RemoveGotFocus(_gotFocusToken)));
        if (_lostFocusToken.Value != 0) cleanup(() => NativeMethods.Check(controller.RemoveLostFocus(_lostFocusToken)));
    }
}
