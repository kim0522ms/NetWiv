`--native-cursors` checks the owned Win32 grab/grabbing cursor pixels, hotspots,
replacement, default reset, visibility and close cleanup. It reads only the
fixture's cursor bitmaps, preserves shared IDC handles and uses a hidden owned
window for direct `WM_SETCURSOR` and synthetic `WM_DPICHANGED` notifications.

Direct frame messages do not prove actual mouse routing over WebView2 content.
`--cursor-interaction` separately uses guarded `SendInput`, trusted page pointer
acknowledgments and native global cursor bitmap readback. It checks composition
hosting, visibility, navigation, child inheritance, reparenting and close cleanup,
including native file drops before and after reparenting.
If the fixture cannot own the foreground and exact input target, it fails without
authorizing input into another window.

A windowed WebView2 uses a browser-process child HWND. Native cursor icon and
visibility overrides are unsupported there: their capabilities are absent and
requests throw `NotSupportedException`. The interaction fixture checks these
negative cases while the browser retains its own page cursor. Composition hosting
owns the input surface and supports native overrides. The existing automatic
creation policy selects composition for `ExternalDropMode.NativeFiles`; selecting
that mode also changes drag/drop behavior and is not a cursor-only option. Explicit
[`WindowsDesktopBackendOptions.WebViewHosting`](../../src/NetWiv.Desktop.Windows/README.md)
can select composition while keeping Browser drop behavior. `--hosting-policy`
checks that path with real Browser file payloads, internal text drag, trusted
click/text/Tab/wheel input, nonfocusable input, native cursor readback, mode and
navigation revocation, child reparenting and teardown. Its creation matrix also
checks Automatic and explicit Windowed hosting, including rejected NativeFiles
creation before profile allocation.

Neither fixture establishes physical movement between monitors or cursor
appearance on different backgrounds. Synthetic DPI notifications do not change
monitor settings. No fixture changes the system cursor configuration.
