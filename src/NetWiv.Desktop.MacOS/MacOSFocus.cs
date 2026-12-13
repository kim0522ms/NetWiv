using System.Diagnostics;

namespace NetWiv.Desktop.MacOS;

internal sealed partial class MacOSWindowHost : IWebViewInputHost
{
    private readonly MacFocusTransition focusTransition = new();
    public WebViewInputCapabilities InputCapabilities => WebViewInputCapabilities.Focus | WebViewInputCapabilities.FocusTraversal
        | WebViewInputCapabilities.DisableExternalDrop | WebViewInputCapabilities.NativeFileDrop;

    ValueTask IWebViewInputHost.FocusAsync(WebViewFocusDirection direction)
    {
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (direction == WebViewFocusDirection.Programmatic) return EnterFocusAsync(activateParent: false, bestEffort: false);
        var nonce = _nonce ?? throw new InvalidOperationException("Directional entry requires a committed document.");
        return Mutate(() =>
        {
            if (nonce != _nonce) throw new OperationCanceledException("The focus document changed.");
            EnterFocusOnUi(activateParent: false, bestEffort: false);
            return AppleNative.WindowEvaluate(_native, Guard(WebKitFocus.Entry(direction), nonce));
        });
    }

    ValueTask IWebViewInputHost.SetExternalDropModeAsync(ExternalDropMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        return Mutate(() => AppleNative.WebViewDropMode(_native, (int)mode));
    }

    internal ValueTask RequestInitialFocusAsync() => EnterFocusAsync(activateParent: true, bestEffort: true);

    private ValueTask EnterFocusAsync(bool activateParent, bool bestEffort) => activateParent && !bestEffort
        ? new(AwaitWindowFocusAsync())
        : new(_backend.Dispatcher.InvokeAsync(() => { EnterFocusOnUi(activateParent, bestEffort); return true; }).AsTask());

    private async Task AwaitWindowFocusAsync()
    {
        var execution = UiExecutionContext.Capture();
        IDisposable? cancellation = null;
        var ownsRequest = false;
        var pending = await _backend.Dispatcher.InvokeAsync(() =>
        {
            void Validate() { execution.Validate(); EnsureOpen(); }
            var task = focusTransition.Begin(Validate, Stopwatch.GetTimestamp() + 5 * Stopwatch.Frequency,
                () =>
                {
                    ownsRequest = true;
                    var target = focusTransition.Current!;
                    cancellation = execution.RegisterCancellation(() =>
                    {
                        using var scope = UiExecutionContext.Suppress();
                        var error = new OperationCanceledException("The calling document was revoked during focus acquisition.");
                        focusTransition.FailWaiter(target, error);
                        try { _backend.Dispatcher.PostSystem(() => focusTransition.FailIfCurrent(target, error)); }
                        catch (InvalidOperationException) when (_backend.IsStopping) { }
                        catch (Exception failure) { _backend.CallbackFailed(failure); }
                    });
                    MacFocusRequest.Execute(true, false, Validate,
                        () => AppleNative.WindowActivateApplication(_native), () => AppleNative.WindowFocus(_native), () => 1);
                });
            ObservePendingFocusOnUi();
            return task;
        }).ConfigureAwait(false);
        try
        {
            if (ownsRequest) await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            else await MacFocusTransition.WaitForCallerAsync(pending, execution).ConfigureAwait(false);
            execution.Validate();
        }
        catch (TimeoutException error)
        {
            focusTransition.FailWaiter(pending, error);
            try { _backend.Dispatcher.PostSystem(() => focusTransition.FailIfCurrent(pending, error)); }
            catch (InvalidOperationException) when (_backend.IsStopping) { }
            catch (Exception failure) { _backend.CallbackFailed(failure); }
            _ = pending.Exception;
            throw;
        }
        finally { cancellation?.Dispose(); }
    }

    private void ObservePendingFocusOnUi()
    {
        if (focusTransition.Current is null) return;
        try
        {
            var state = SnapshotOnUi();
            focusTransition.Observe(state.Enabled && state.Focusable == true && state.Visible && state.State != WindowState.Minimized,
                state.Focused, Stopwatch.GetTimestamp(), () => AppleNative.WebViewFocus(_native));
        }
        catch (Exception error) { focusTransition.Fail(error); }
    }

    internal void EnterFocusOnUi(bool activateParent, bool bestEffort)
    {
        var execution = UiExecutionContext.Capture();
        var parent = childOwner?.CurrentParent ?? this;
        void Validate()
        {
            execution.Validate(); EnsureOpen(); parent.EnsureOpen();
            if (!ReferenceEquals(parent, childOwner?.CurrentParent ?? this))
                throw new OperationCanceledException("The WKWebView parent changed during focus acquisition.");
        }
        MacFocusRequest.Execute(activateParent, bestEffort, Validate,
            () => AppleNative.WindowActivateApplication(_native), () => AppleNative.WindowFocus(_native),
            () => AppleNative.WebViewFocus(_native));
    }
}

internal static class MacFocusRequest
{
    internal static void Execute(bool activateParent, bool bestEffort, Action validate,
        Func<int> requestActivation, Func<int> requestKeyWindow, Func<int> enterBrowser)
    {
        validate();
        if (activateParent)
        {
            var activated = requestActivation();
            validate();
            if (activated == 0)
            {
                if (bestEffort) return;
                throw new InvalidOperationException("The AppKit window does not currently permit activation.");
            }
            var keyed = requestKeyWindow();
            validate();
            if (keyed == 0)
            {
                if (bestEffort) return;
                throw new InvalidOperationException("The AppKit window no longer permits key-window acquisition.");
            }
        }
        var entered = enterBrowser();
        validate();
        if (entered == 0 && !bestEffort)
            throw new InvalidOperationException("WKWebView focus requires an active, visible, unminimized, enabled and focusable current parent.");
    }
}
