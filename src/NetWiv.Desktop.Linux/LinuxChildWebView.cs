using System.Runtime.InteropServices;

namespace NetWiv.Desktop.Linux;

internal sealed partial class LinuxWindow
{
    public ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds, WebViewCallbacks callbacks, CancellationToken beforeAdmission = default) =>
        CreateWebViewAsync(options, bounds, callbacks, false, beforeAdmission);
    public ValueTask<IChildWebViewHost> CreateWebViewAsync(WebViewOptions options, LogicalRect bounds, WebViewCallbacks callbacks, bool initiallyFocused, CancellationToken beforeAdmission = default) =>
        _owner.CreateViewAsync<IChildWebViewHost>(options, () =>
        {
            EnsureLive();
            if (_parent is not null) throw new NotSupportedException("Child WebViews require a top-level window parent.");
            if (initiallyFocused && !_owner.SupportsWindowFocusPolicy) throw new NotSupportedException("Initial child browser focus is supported only on X11.");
            ValidateChildBounds(bounds);
            var child = new LinuxWindow(_owner, new WindowOptions(), options, callbacks, this, bounds, initiallyFocused);
            return new LinuxChildWebView(child);
        }, beforeAdmission);
    private static void ValidateChildBounds(LogicalRect bounds)
    {
        if (!double.IsFinite(bounds.X) || !double.IsFinite(bounds.Y) || bounds.X < 0 || bounds.Y < 0 || bounds.X > int.MaxValue || bounds.Y > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(bounds));
        Round(bounds.Width); Round(bounds.Height);
    }
    private void ApplyChildBounds(LogicalRect bounds)
    {
        ValidateChildBounds(bounds);
        ChildNative.gtk_widget_set_halign(_view, 1); ChildNative.gtk_widget_set_valign(_view, 1);
        ChildNative.gtk_widget_set_margin_start(_view, checked((int)Math.Round(bounds.X, MidpointRounding.AwayFromZero)));
        ChildNative.gtk_widget_set_margin_top(_view, checked((int)Math.Round(bounds.Y, MidpointRounding.AwayFromZero)));
        ChildNative.gtk_widget_set_size_request(_view, Round(bounds.Width), Round(bounds.Height));
    }
    internal sealed class LinuxChildWebView(LinuxWindow state) : IChildWebViewHost, IGuardedUtf8DocumentHost, IWebViewFeaturesHost, IWebViewAppearanceHost, IWebViewPrintHost, IWebViewBrowsingDataHost, IWebViewInputHost
    {
        internal LinuxWindow State => state;
        public WebViewInputCapabilities InputCapabilities => state.InputCapabilities;
        public ValueTask FocusAsync(WebViewFocusDirection direction) => state.FocusAsync(direction);
        public ValueTask SetExternalDropModeAsync(ExternalDropMode mode) => state.SetExternalDropModeAsync(mode);
        WebViewAppearanceCapabilities IWebViewAppearanceHost.Capabilities => ((IWebViewAppearanceHost)state).Capabilities;
        WebViewPrintCapabilities IWebViewPrintHost.Capabilities => ((IWebViewPrintHost)state).Capabilities;
        public BrowsingDataKinds SupportedDataKinds => state.SupportedDataKinds;
        public ValueTask ClearBrowsingDataAsync(BrowsingDataKinds kinds) => state.ClearBrowsingDataAsync(kinds);
        public ValueTask SetUserAgentAsync(string? agent) => state.SetUserAgentAsync(agent);
        public ValueTask SetBackgroundColorAsync(RgbaColor color) => state.SetBackgroundColorAsync(color);
        public ValueTask ShowPrintDialogAsync(WebViewPrintDialog dialog) => state.ShowPrintDialogAsync(dialog);
        public IWindowHost Parent => state._parent ?? throw new ObjectDisposedException(nameof(LinuxChildWebView));
        public WebViewCapabilities Capabilities => ((IWebViewFeaturesHost)state).Capabilities;
        public ValueTask NavigateAsync(Uri destination) => state.NavigateAsync(destination);
        public ValueTask EvaluateAsync(string script) => state.EvaluateAsync(script);
        public ValueTask EvaluateDocumentAsync(string nonce, string script) => state.EvaluateDocumentAsync(nonce, script);
        public ValueTask EvaluateDocumentAsync(GuardedDocumentScript script) => state.EvaluateGuardedDocumentAsync(script, this);
        public ValueTask EvaluateDocumentAsync(GuardedUtf8DocumentScript script) => state.EvaluateGuardedDocumentAsync(script, this);
        public ValueTask SetBoundsAsync(LogicalRect bounds) => state.Mutate(() => state.ApplyChildBounds(bounds));
        public ValueTask SetVisibleAsync(bool visible) => state.Mutate(() => { if (visible) FeatureNative.gtk_widget_show(state._view); else Native.gtk_widget_hide(state._view); });
        public ValueTask ReparentAsync(IWindowHost parent, LogicalRect bounds) => state.Mutate(() =>
        {
            if (parent is not LinuxWindow target || target._closed || target._parent is not null || target._owner != state._owner)
                throw new ArgumentException("A live top-level GTK window from this session is required.", nameof(parent));
            if (target._reservePointer != state._reservePointer)
                throw new NotSupportedException("A child WebView cannot move between windows with different pointer lock policies.");
            ValidateChildBounds(bounds);
            state.RevokeFileDrop();
            state._callbacks.InvalidateDocument();
            state._lease = null;
            state._document = null;
            state._navigation++;
            state._activationGeneration++;
            state.CancelResources();
            var old = state._parent!;
            state._focusAdmissionSuspended = true;
            try
            {
                ChildNative.gtk_container_remove(old._container, state._view);
                ChildNative.gtk_overlay_add_overlay(target._container, state._view);
                target.RaiseOverlay();
                old._children.Remove(state); target._children.Add(state);
                state._parent = target; state._window = target._window;
                state.ApplyChildBounds(bounds);
            }
            finally { state._focusAdmissionSuspended = false; }
        });
        public ValueTask RefreshDocumentAsync() => RefreshDocumentAsync(CancellationToken.None);
        public async ValueTask RefreshDocumentAsync(CancellationToken closing)
        {
            var refresh = await state._owner.Dispatcher.InvokeAsync(() =>
            {
                state.EnsureLive();
                var generation = ++state._activationGeneration;
                return (generation, navigation: state._navigation, operation: state._committed is { } uri ? state.ActivateAsync(state._navigation, uri) : Task.CompletedTask);
            });
            try { await refresh.operation.WaitAsync(closing).ConfigureAwait(false); }
            catch (OperationCanceledException) when (closing.IsCancellationRequested && !refresh.operation.IsCompleted)
            {
                await state._owner.Dispatcher.InvokeSystemAsync(() =>
                {
                    if (!state._closed && state._activationGeneration == refresh.generation && state._navigation == refresh.navigation)
                    {
                        state._activationGeneration++; state._lease = state._document = null;
                        state._callbacks.InvalidateDocument();
                        foreach (var evaluation in state._evaluations.Where(item => item.Navigation == refresh.navigation).ToArray()) Native.g_cancellable_cancel(evaluation.Cancellable);
                    }
                    return true;
                }).ConfigureAwait(false);
                throw;
            }
        }
        public ValueTask CloseAsync() => state.CloseAsync();
        public ValueTask<WebViewSnapshot> GetSnapshotAsync() => ((IWebViewFeaturesHost)state).GetSnapshotAsync();
        public ValueTask ReloadAsync() => state.ReloadAsync();
        public ValueTask StopAsync() => state.StopAsync();
        public ValueTask GoBackAsync() => state.GoBackAsync();
        public ValueTask GoForwardAsync() => state.GoForwardAsync();
        public ValueTask SetZoomAsync(double factor) => state.SetZoomAsync(factor);
        public ValueTask SetDevToolsAsync(bool open) => state.SetDevToolsAsync(open);
    }
}
internal static partial class ChildNative
{
    private const string Gtk = "libgtk-3.so.0";
    [LibraryImport(Gtk)] internal static partial nint gtk_overlay_new();
    [LibraryImport(Gtk)] internal static partial int gtk_widget_translate_coordinates(nint source, nint destination,
        int x, int y, out int clientX, out int clientY);
    [LibraryImport(Gtk)] internal static partial void gtk_overlay_add_overlay(nint overlay, nint widget);
    [LibraryImport(Gtk)] internal static partial void gtk_container_remove(nint parent, nint child);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_halign(nint widget, int align);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_valign(nint widget, int align);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_margin_start(nint widget, int margin);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_margin_top(nint widget, int margin);
    [LibraryImport(Gtk)] internal static partial void gtk_widget_set_size_request(nint widget, int width, int height);
}
