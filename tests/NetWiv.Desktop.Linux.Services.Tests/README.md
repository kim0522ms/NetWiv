# Linux services checks

The regular test executable uses synthetic application data. Its optional private
D-Bus fixture checks protocol submissions; it does not establish that a desktop
displayed a notification or played audio.

`--images` runs only the shared synthetic PNG/ICO decoder checks and native
backend teardown. It creates no windows and performs no clipboard, tray or
notification operations. The fixtures assert exact RGBA/dimensions for Adam7,
palette/16-bit PNG, BMP/PNG ICO frames, V2/V3/V4/V5 headers, RGB565/RGB888
bitfields, RLE4/8 runs/deltas/padding, largest-frame selection and an owned
temporary file. They also reject empty, unsupported, truncated, out-of-range,
oversized and incomplete-scanline inputs, invalid masks/palette indices and RLE
overruns/truncation, then decode a valid image again.
Run both the managed and freshly published NativeAOT executable on an owned
display; Linux requires `libpng16.so.16` and GdkPixbuf.

Use an owned display/seat for the full clipboard checks. When validating owned
windows on an existing Wayland compositor, `--exclude-clipboard` omits all
clipboard operations, prints the exclusion and labels the result a partial gate.
It must not be reported as the full services or Wayland clipboard gate.

For actual X11 input and an owned StatusNotifier host, build this project and run:

```sh
bash scripts/run-linux-services-interaction.sh timeout 90s /absolute/test-apphost
```

Repeat with the freshly published NativeAOT apphost. The helper creates a private
D-Bus session, Xvfb display, window manager and temporary XDG directories. It
requires `dbus-run-session`, `xvfb-run`, `xfwm4`, `xfce4-panel` with its systray
plugin, `xprop`, GTK3, Ayatana AppIndicator and the XTest library. The test owns
the panel process and verifies the watcher's process ancestry before controlling
it. It never restarts the user's panel or shell. No clipboard operation is part
of this interaction mode.

This mode sends real XTest keyboard and pointer input. It checks GTK accelerator
admission with disabled ancestors and enabled aliases, a current GTK popup,
owned-window Hide while preserving a sibling window's visibility,
XCB shortcut press/release, and selection of the sole owned panel's actual tray
menu. Initial creation, complete menu replacement, failed preparation and graph
mutation from an activation callback are checked through the exported dbusmenu
layout and subsequent actual menu selection. The test-only panel geometry
locator does not provide an AppIndicator rectangle or raw pointer capability.
Virtual X11 input does not establish physical desktop or Wayland interaction.

Pass `--services` before the executable command to run the regular full services
suite on this same private X11 display instead of the interaction mode. Set
`NETWIV_TEST_PRIVATE_DBUS_CHILD=1` to include its synthetic protocol fixture.
The regular suite also activates owned GTK menu rows directly to check disabled
ancestors, alias paths and retained-popup mutation before a Hide effect. Those
admission checks are distinct from the interaction mode's real XTest input.

Watcher recovery is a separate opt-in check:

```sh
bash scripts/run-linux-services-interaction.sh timeout 90s /absolute/test-apphost --watcher-recovery
```

`--tray-only` additionally omits creation of an application window. Recovery
restarts only the fixture's retained panel process, verifies re-registration,
and checks hidden state, current icon and menu before showing the icon again.
`G_DEBUG=fatal-criticals` remains enabled; a crash is a failed recovery check,
never a passing skip. The production adapter now uses its own AppIndicator
subclass with legacy GtkStatusIcon/XEmbed fallback disabled. Its supported
Ayatana 0.5.90 public class ABI is checked before any class-field write. An
unknown class layout is unsupported. A StatusNotifier host is required; the
adapter does not display an XEmbed icon when that host disappears.

`--x11-panel` exercises the separate opt-in X11 tray backend. Start an owned
Xvfb session with a private session bus, an XEmbed tray panel (e.g. trayer),
a window manager with `_NET_CLIENT_LIST_STACKING` (e.g. Openbox) and
`NETWIV_TEST_INTERACTION_SESSION=panel`. The test verifies fullscreen and the
stacking order of two application windows, then sends XTest motion, button
and keyboard events to the embedded icon. It checks enter, move, leave, Enter,
Space, the Menu key, mouse/keyboard disambiguation and popup selection before
and after hiding and remapping the icon. The test supplies focus to its sole
mapped GtkPlug. It cannot establish that a particular panel provides keyboard
navigation or restores focus after the panel process restarts. Use only an
isolated display. The same test checks AppIndicator menu removal.
If a service owns `com.canonical.Unity`, it requests progress, a numeric badge,
then clears both. Verify the emitted `com.canonical.Unity.LauncherEntry.Update`
signals separately from visible rendering by the shell.


`--ayatana-baseline` runs the same transition using direct public GTK/Ayatana
calls, without a Desktop backend, WebKit, dispatcher, menu driver or services
instance. The unmodified native class has reproduced the timing-dependent
`gdk_window_thaw_toplevel_updates` critical after passive-to-active recovery. It
is an explicit native-library regression reproducer, excluded from the normal
green input gate. A successful individual baseline run does not erase that
failure. Add `--status-notifier-only` to exercise the same owned-subclass remedy
through six alternating active/passive watcher replacements, with current icon
and menu assertions. Neither mode changes the process-wide parent class.
Its public source references are Ayatana's
[watcher recovery and fallback implementation](https://github.com/AyatanaIndicators/libayatana-appindicator/blob/0.5.90/src/app-indicator.c)
and [AppIndicator class ABI](https://github.com/AyatanaIndicators/libayatana-appindicator/blob/0.5.90/src/app-indicator.h).

The optional `ayatana-abi-check.c` maintainer fixture compares compiler/header
`offsetof` and `sizeof` results with the managed projection and the installed
library's queried sizes. It needs a C compiler and the Ayatana development
headers; consumers do not build or ship this helper. Run from the repository:

```sh
probe=$(mktemp)
cc -Wall -Wextra -Werror tests/NetWiv.Desktop.Linux.Services.Tests/ayatana-abi-check.c \
  -o "$probe" $(pkg-config --cflags --libs ayatana-appindicator3-0.1)
"$probe"
rm -f -- "$probe"
```
