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
and null while hidden or awaiting the panel. Pointer tracking and keyboard
activation are unavailable. StatusNotifier never selects this path implicitly.
Wayland has no XEmbed panel in the native display connection.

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
