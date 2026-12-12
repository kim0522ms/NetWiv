namespace NetWiv.Desktop.Bindings;

public sealed partial class DesktopGuestBindings
{
    private void RegisterAdvanced(EndpointRegistry endpoints)
    {
        Add(endpoints, "window.interactionCapabilities", json.WindowTarget, json.Int32, (r, c) =>
            (int)((Target(c, r.WindowId).Host as IWindowInteractionHost)?.Capabilities ?? WindowInteractionCapabilities.None));
        Mutate(endpoints, "window.cursor", json.WindowCursorRequest, (r, c) => Target(c, r.WindowId).SetCursorAsync(r.Icon));
        Mutate(endpoints, "window.cursorVisible", json.WindowFlagRequest, (r, c) => Target(c, r.WindowId).SetCursorVisibleAsync(r.Value));
        Mutate(endpoints, "window.cursorPosition", json.WindowPositionRequest, (r, c) => Target(c, r.WindowId).SetCursorPositionAsync(r.Position));
        Mutate(endpoints, "window.cursorGrab", json.WindowCursorGrabRequest, (r, c) => Target(c, r.WindowId).SetCursorGrabAsync(r.Mode));
        Mutate(endpoints, "window.hitTest", json.WindowFlagRequest, (r, c) => Target(c, r.WindowId).SetHitTestVisibleAsync(r.Value));
        Mutate(endpoints, "window.moveDrag", json.WindowTarget, (r, c) => Target(c, r.WindowId).BeginMoveDragAsync());
        Mutate(endpoints, "window.resizeDrag", json.WindowResizeDragRequest, (r, c) => Target(c, r.WindowId).BeginResizeDragAsync(r.Edge));
        Mutate(endpoints, "window.attention", json.WindowAttentionRequest, (r, c) => Target(c, r.WindowId).SetAttentionAsync(r.Kind, r.Requested));
        Mutate(endpoints, "window.progress", json.WindowProgressRequest, (r, c) => Target(c, r.WindowId).SetTaskbarProgressAsync(r.Progress));
        Mutate(endpoints, "window.badge", json.WindowBadgeRequest, (r, c) =>
            Target(c, r.WindowId).SetBadgeAsync(r.Text is null ? null : ValidateText(r.Text, 256)));
        Mutate(endpoints, "window.workspaces", json.WindowFlagRequest, (r, c) => Target(c, r.WindowId).SetVisibleOnAllWorkspacesAsync(r.Value));
        Mutate(endpoints, "window.titleBar", json.WindowTitleBarRequest, (r, c) => Target(c, r.WindowId).SetTitleBarStyleAsync(r.Style));
        Mutate(endpoints, "window.owner", json.WindowOwnerRequest, (r, c) =>
            Target(c, r.WindowId).SetOwnerAsync(r.OwnerWindowId is null ? null : Target(c, r.OwnerWindowId)));
        AddAsync(endpoints, "webview.presentationCapabilities", json.WebViewTarget, json.WebViewPresentationInfo, (r, c) => WithView<WebViewPresentationInfo>(c, r.WindowId, r.WebViewId, view =>
        {
            var host = view.Host;
            return ValueTask.FromResult(new WebViewPresentationInfo((int)((host as IWebViewAppearanceHost)?.Capabilities ?? WebViewAppearanceCapabilities.None),
                (int)((host as IWebViewPrintHost)?.Capabilities ?? WebViewPrintCapabilities.None)));
        }));
        Mutate(endpoints, "webview.userAgent", json.WebViewUserAgentRequest, (r, c) =>
            WithView(c, r.WindowId, r.WebViewId, view => view.SetUserAgentAsync(r.UserAgent is null ? null : ValidateText(r.UserAgent, 4096))));
        Mutate(endpoints, "webview.background", json.WebViewBackgroundRequest, (r, c) =>
        {
            ArgumentNullException.ThrowIfNull(r.Color);
            return WithView(c, r.WindowId, r.WebViewId, view => view.SetBackgroundColorAsync(new(r.Color.Red, r.Color.Green, r.Color.Blue, r.Color.Alpha)));
        });
        Mutate(endpoints, "webview.print", json.WebViewPrintRequest, (r, c) => WithView(c, r.WindowId, r.WebViewId, view => view.ShowPrintDialogAsync(r.Dialog)));
    }

}
