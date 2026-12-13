# Windows WebView hosting

The default `new WindowsDesktopBackend()` retains `Automatic` hosting: views
created with `ExternalDropMode.NativeFiles` use composition, while Browser and
Disabled views use windowed WebView2. A windowed browser owns its child HWND and
cursor, so native cursor icon and visibility overrides are unsupported there.
Automatic evaluates each view separately, so a composition primary view can
still have windowed children. A parent's native cursor override cannot control
those browser-owned surfaces. Explicit Composition keeps all views in that
backend on the native input path.

Select composition explicitly when an application needs native cursor control
while retaining browser drag/drop behavior:

```csharp
var backend = new WindowsDesktopBackend(new WindowsDesktopBackendOptions
{
    WebViewHosting = WindowsWebViewHosting.Composition
});
```

The backend snapshots and validates this creation policy. It applies to primary
and child views. Each view keeps its original controller throughout navigation,
reparenting and drop-mode changes; no runtime conversion or recreation occurs.
`Windowed` explicitly rejects NativeFiles before native window or profile
allocation. `Composition` requires WebView2 composition, drag forwarding and
external-drop-control interfaces; missing support throws without a fallback.

Hosting and drop behavior are separate decisions. Browser forwards incoming OLE
drag operations to WebView2 without native path callbacks. Disabled rejects
incoming drops. NativeFiles consumes COPY-capable CF_HDROP paths for host-only
callbacks and does not import them into the DOM. Composition views can change
between these drop modes without replacing their controller. NativeFiles cannot
distinguish an internal browser drag from another native source and rejects
unsupported formats. No mode grants file access from an observed path.

Automatic remains the default because composition hosting changes native input
and drag/drop routing. Focused managed and NativeAOT checks are separate from
physical IME, pen/touch and cross-monitor acceptance. See the owned
[cursor fixture](../../tests/NetWiv.Desktop.Windows.Smoke/README.cursor.md) for
its execution scope and limits.

## Overlay title bar and virtual desktops

`SetTitleBarStyleAsync(WindowTitleBarStyle.Overlay)` extends the client into
the caption while keeping the Win32 frame and resize borders. Draw the title,
minimize, maximize, restore and close controls in HTML. Invoke
`BeginMoveDragAsync` during the left-button gesture on a drag region.
`Default` restores the standard title bar. `SetDecorationsAsync` also leaves
overlay mode. Windows does not expose supported app control of pinning to
all virtual desktops. Press Win+Tab, right-click the window in Task View and
choose **Show this window on all desktops**.

## Browser context language

`BrowserContextOptions.Language` selects WebView2's display language and HTTP
`Accept-Language`. WebView2 chooses a supported locale, so a regional input tag
need not be preserved literally: the native check observed `fr-FR` becoming
`fr`. The backend passes the complete validated tag to WebView2; it does not
change Windows language settings or global browser settings. See the
[WebView2 Language contract](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2environmentoptions#get_language).

## Engine options check

`BrowserContextOptions.GeneralAutofillEnabled` optionally controls WebView2's
general autofill, separately from password autosave. This is a profile-shared
setting. `null` never writes it, and does not promise persistence across native
controller/profile recreation: the engine supplies the new view's value.
Live NetWiv owners in this process must agree on the complete persistent-profile
policy, including `null` versus an explicit value. Conflicting creation is
rejected before HWND or WebView2 allocation. Matching owners share a short
asynchronous settings commit gate; failure restores the prior native settings
before another creation can commit. Closure releases the reservation after the
controller and any pending creation have retired, without waiting for another
process sharing that persistent profile to exit. Applications sharing a profile
across processes must coordinate this policy themselves; external consumers can
change the same native profile settings.

`WebViewOptions.ZoomHotkeysEnabled` optionally controls browser zoom shortcuts
and Ctrl+mouse-wheel zoom for that view. Siblings remain independent and
`SetZoomAsync` remains available. `null` preserves the engine default. Both
policies currently belong to the C# host creation API; guest creation does not
automatically receive additional settings or authority. Explicit requests on
unsupported backends throw rather than silently accepting a requested default.

Enable `BrowserContextOptions.BrowserExtensionsEnabled` before creating the
view. The Windows host can then call
`await view.AddBrowserExtensionAsync(trustedAbsoluteFolder)` with an unpacked
local extension containing `manifest.json`. This changes the browser profile
and may persist across restarts. Only choose application-controlled folders.
There is no guest endpoint for loading extensions. Cancellation applies before
admission. The host waits for WebView2 to finish installation.

The `--browser-policy` maintained smoke checks an extension content script on
a synthetic page, overlay sizing and restoration, native defaults/readback,
profile sharing and isolation, conflicting and failed creation rollback,
retirement, concurrent reservation and revoked-caller cleanup. Run it in managed
and freshly published NativeAOT modes. Settings readback does not establish
visible autofill suggestions, saved credential handling or actual keyboard
interaction; these remain separate from this focused check and the wider engine
options case.

Run the maintained native fixture from the repository root:

```powershell
dotnet run --project tests/NetWiv.Desktop.Windows.Smoke -c Release -- --engine-options
```

Published managed self-contained and NativeAOT smoke apphosts accept the same
`--engine-options` argument. Both passed the check with an owned, nonforwarding
loopback proxy and synthetic pages. Assertions cover the proxy response nonce,
exact `fr`/`ja` locales in the DOM and HTTP headers, initial and runtime
User-Agent overrides, reset to the quoted browser-argument User-Agent, child
context isolation, and closed-view admission and cleanup. This check does not
validate printing, background presentation or DevTools interaction.

## Developer tools permission

`WebViewOptions.DevTools` permits developer tools for that view; it does not
open them automatically. The default is `false`, which rejects explicit host
and guest requests to open developer tools. Primary and child views have
independent creation settings.

Enabled views expose [OpenDevToolsWindow](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2#opendevtoolswindow)
through `SetDevToolsAsync(true)`. WebView2 has no public close or open-state
operation in the Win32 interface. `CloseDevTools` is absent, close requests
throw `NotSupportedException`, and `WebViewSnapshot.DevToolsOpen` remains
`null` even after a successful open request. The `--devtools-policy` smoke
exercises these paths on primary and child views. It checks the API result
and view teardown without inspecting or manipulating the DevTools UI.
