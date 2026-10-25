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

## Browser context language

`BrowserContextOptions.Language` selects WebView2's display language and HTTP
`Accept-Language`. WebView2 chooses a supported locale, so a regional input tag
need not be preserved literally: the native check observed `fr-FR` becoming
`fr`. The backend passes the complete validated tag to WebView2; it does not
change Windows language settings or global browser settings. See the
[WebView2 Language contract](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2environmentoptions#get_language).

## Engine options check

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

Windows supports an explicit open request for enabled views. WebView2 has no
supported close or open-state query in this backend: close requests throw
`NotSupportedException`, and `WebViewSnapshot.DevToolsOpen` remains `null`.
The focused `--devtools-policy` smoke checks disabled-view rejection and these
capability boundaries on real primary and child hosts; it does not claim
developer-tools UI interaction or close support.
