# GTK desktop integration

Use `LinuxDesktopServices` on the owning desktop dispatcher. A GTK menu with
`MenuAction.Quit` requests normal backend shutdown, including preparation and
drain. The action is available on window, popup and tray menus when the
dispatcher belongs to the Linux backend. Check `Menus.SupportedActions` if
constructing services with a different dispatcher.

## Tray selection

`CreateTrayIcon` uses the Ayatana StatusNotifier path. Use `tray.Update("")` to
detach the menu and release its graph. AppIndicator still needs a native menu,
so it receives an empty one. This backend uses the host's click policy.
It cannot report raw pointer events, tooltips or icon geometry.

`CreateX11TrayIcon` is an explicit alternative for a GTK3 X11 session whose
panel owns the XEmbed tray selection. Check `IsX11TrayAvailable` before use.
This path supports tooltips, visibility, icon replacement, button events and
`TrayMenuPolicy`. `GetRectangle()` returns physical coordinates when embedded
and null while hidden or awaiting the panel. StatusNotifier never selects this
path implicitly. Wayland has no XEmbed panel in the native display connection.

### X11 input

Subscribe to `IInteractiveDesktopTrayIcon.PointerEvent` and inspect the icon's
`InteractionCapabilities`. The X11 backend resolves its own
[status icon XID](https://docs.gtk.org/gtk3/method.StatusIcon.get_x11_window_id.html)
to a local GTK plug. When available, `PointerTracking` is true and the app
receives `Enter`, `Move` and `Leave` with captured screen coordinates. Consecutive
motion events can be combined while the dispatcher is busy. Tracking is scoped
to the embedded icon, using [GTK motion events](https://docs.gtk.org/gtk3/signal.Widget.motion-notify-event.html).
It does not monitor pointer movement elsewhere. If GTK cannot identify the
icon's own plug, `PointerTracking` stays false.

`KeyboardActivation` indicates support for keys delivered to the icon. The
[panel must provide focus](https://specifications.freedesktop.org/xembed/latest-single/).
GTK's [status icon implementation](https://gitlab.gnome.org/GNOME/gtk/-/blob/gtk-3-24/gtk/deprecated/gtkstatusicon.c)
uses the same activation signal for clicks and keys. The backend checks the
[triggering event](https://docs.gtk.org/gtk3/func.get_current_event.html) to
distinguish them. Return and Space produce `KeyboardActivate` at the icon
center. A menu key produces `ContextMenu`. These events have no mouse button.
The coarse `Activated` event maps them to primary and context actions,
respectively. `PrimaryAndContext` opens a menu for either action. `ContextOnly`
opens it for the menu key. `None` delivers events without opening a menu.
Mouse activation generates no additional keyboard event.

The default [StatusNotifier protocol](https://specifications.freedesktop.org/status-notifier-item/latest/status-notifier-item.html)
exposes discrete actions without a key origin or a continuous pointer stream.
The X11 features do not change this default or add a Wayland input backend.

## Application launcher

On desktops advertising `com.canonical.Unity`, check `IsLauncherAvailable` then
call `SetLauncherProgress("org.example.App.desktop", 0.5)` or
`SetLauncherBadge("org.example.App.desktop", 12)`. The desktop file must
identify the installed application. Progress ranges from 0 to 1. Badges are
nonnegative counts. Pass null to clear each indicator. The service updates
one application ID at a time and clears active indicators on disposal.

The shell controls rendering. The API confirms dispatch of the LauncherEntry
signal. It does not establish that a dock displays the indicator. The
per-window taskbar and badge operations remain unsupported on Linux.

## Window appearance and positioning

`SetTitleBarStyleAsync(WindowTitleBarStyle.Overlay)` displays GTK controls over
the client area. The desktop title is bound to the header. Use a drag gesture
on the header to move the window, or its buttons to minimize, maximize and
close. Reserve space for the controls in the page. Selecting `Hidden` hides
both bars. Selecting `Default` or enabling decorations restores the system bar.

`WindowEffect.Blur` is opt-in. The GTK backend requires an X11 RGBA visual and
a compositing manager advertising `_KDE_NET_WM_BLUR_BEHIND_REGION` on the root
window when creating the window. Check `WindowCapabilities.Effects` and give
WebKit a translucent background. Opaque page content covers the blur. Selecting
`None` removes the property. The compositor decides the actual appearance.
Acrylic, Mica and Wayland blur are unsupported. A synthetic compositor property
test establishes the protocol request and removal only.

On native Wayland, `GetCapabilitiesAsync` omits `Position`, `AlwaysOnTop` and
`Focusable`. The interaction capabilities omit `Workspaces` and absolute cursor
placement. Global movement, centering, forced topmost placement, pinning to all
workspaces and nondefault focus policies are rejected. Use the compositor's
placement, a pointer-initiated move or resize, and size/state restoration.
On Sway, the Linux backend can [move a single owned window to a numbered
workspace](desktop-wayland-placement.ko.md). For tray menus, use the panel
instead of a global popup anchor. An X11 session has its own capabilities and
can expose global positions. The backend never switches display protocols
automatically.
