# Direct desktop services

`NetWiv.Desktop.Services` provides a typed, UI-owned menu graph and Windows,
GTK3 and AppKit adapters behind `IDesktopServices`. It references
`NetWiv.Desktop`; it does not use the legacy JSON runtime, Rust service
libraries, reflection discovery or runtime code generation. Windows and Linux
use direct source-generated native imports. AppKit uses the matching small
Objective-C ABI shim shipped with the macOS backend.

Construct the platform service on its running desktop dispatcher. Mutate menus,
tray icons and shortcuts on that dispatcher. Async clipboard, dialog and
notification methods admit work through the dispatcher. Await `DisposeAsync`
before stopping it, particularly while a dialog or portal request is pending.
Use `SupportedCapabilities`, menu `SupportedActions` and placement/popup flags;
missing OS facilities and unsupported actions fail explicitly.

Menu roots and submenus can share logical nodes. `SetItems` prepares all native
projections before committing logical state; failure preserves the graph and
attempts to restore prior native attachments. A rollback failure is reported.
Disposing one attachment preserves the graph and other attachments; destroying
a native window removes its attachment. `ReleaseDetached` releases exactly the
supplied roots/nodes, with no implicit recursive deletion. It rejects objects
referenced by a retained graph, window, application menu or tray. Active popups and About panels
retain their exact snapshot even after logical mutation; `TryReleaseDetached`
returns false only for this temporary native retention. Ownership and other live
references still throw. After release, getters/mutations throw and queued stale
activations are dropped. Keep the exact objects owned by a declarative graph,
swap the tray/attachment first, then release the retired set after popup closure.
Objects not explicitly released live until service disposal.
Native window menu slots have one service owner. The macOS application-menu slot
is also exclusive across services; focused window menus take precedence over its
fallback. Ownership transfers only after detachment, closure or disposal.
Disabled ancestors suppress descendant shortcuts. `ShortcutKey` is platform
neutral, and `Primary` resolves to the platform's primary modifier. Duplicate
resolved shortcuts are rejected. Icons use owned RGBA pixel buffers.
`GetRetainedImages(root)` returns exact image identities held by that root's
retired popup/About snapshots. Include these in an owning resource's pixel
budget until native closure; updating the same logical node does not release its
old pixels early.

`MenuItemOptions.About` supplies `AboutMetadata` only with the About action.
Names, versions, authors, comments, copyright, license, website, credits and a
bounded owned icon are immutable snapshot content. Authors are defensively copied
before publication (at most 64 entries); all limits count UTF-16 code units, with
a 65,536-unit aggregate text limit and a 256-by-256 pixel icon limit. Credits and
display text are plain text. Websites must be absolute HTTP/HTTPS without
credentials; declaring one does not open it. GTK exposes a native user-clicked
website link; Windows displays the address as plain text. These are About UI
interactions, not guest programmatic opener authority.
Windows uses its owned TaskDialog cancellation/parent-lifetime path and GTK uses
GtkAboutDialog. A panel retains its selected metadata/icon through graph changes;
parent destruction and service shutdown close it before native cleanup completes.
`ActionFailed` reports asynchronous menu-action failures on the UI dispatcher.

On Windows, menu accelerators register automatically with the backend's native
message-filter registry. `PreTranslateMessage` remains available for a custom
host; accelerator capability is false without a registered filter. Native
command IDs are allocated process-wide without reuse, with explicit exhaustion
at 65,535. Native command IDs distinguish logical ancestor paths, so a disabled
alias cannot admit a stale command just because another alias is enabled.
Admission checks effective enabled state before native roles run; accelerators
select an enabled path. Menu accelerators cannot use the Windows modifier. Supported native
roles include About, Quit, Hide, Minimize, Maximize, Restore, CloseWindow and
Fullscreen. Edit actions target the focused WebView2 controller in the owning
window. With the Windows or GTK desktop backend dispatcher, `AttachApplication`
installs a default menu for existing and future top-level windows. An explicit
window attachment overrides the default. Detaching the override restores the
current application menu. Popup menus are separate. GTK and Win32 Fullscreen
act on the menu's own top-level window.
Windows and X11 expose `BringAllToFront` for application, window, popup and tray
menus with a backend dispatcher. Only mapped, non-minimized top-level windows
of this application are raised, with the invoking window last. Wayland
omits this action. See [platform contracts](../../docs/desktop-platform-contracts.ko.md).

GTK `Hide` hides exactly the attached native window and preserves sibling
visibility. This is a NetWiv extension beyond the pinned GTK menu baseline;
`HideOthers` remains unsupported. GTK native commands check the exact current
ancestor path, enabled state and unchanged role before their effect and queued
event. A different enabled alias cannot authorize a disabled or removed path in
a retained popup.

Windows tray icons own their HWND registration and HICON, support tooltip,
RGBA/file icons, visibility, clicks, rectangle queries and context menus.
`TaskbarCreated` restores registrations; failure reaches `ShellError`. Desired
visibility is distinct from registration, so failed recovery can be retried with
`SetVisible(true)`. Each add negotiates shell protocol Version 4; callback IDs
are bounded to 16 bits and are never reused within the process, including after
broker destruction. Exhaustion is explicit. The optional
`IInteractiveDesktopTrayIcon` provides button down/up, double-click, pointer
enter/move/leave, keyboard activation and context requests with captured screen
anchors. Leave tracking polls only while this icon is hovered, with at most one
pending dispatcher action. Hide, removal and recovery invalidate queued old
events and tracking. `SetMenuPolicy` selects context-only, primary-and-context
or event-only behavior. The coarse `Activated` event remains available. macOS
supports button, tracking and coordinate events plus all three policies.
Keyboard activation of the AppKit status button emits `KeyboardActivate` at
the icon center. The primary-and-context policy opens the current menu.
Linux AppIndicator uses the desktop's default policy. The opt-in X11 backend
offers button events and click policy on XEmbed panels. It also reports pointer
entry, motion and exit on the icon and distinguishes key activation when the
panel gives the icon focus. Check the [interaction flags](../../docs/desktop-linux-integration.md).
Tray title text is unsupported. Window-bound menu roles cannot be
attached to a tray. Global shortcut reservation is atomic per batch. A bounded
`WH_KEYBOARD_LL` handler reports press and matching key release, ignores repeats,
tracks only modifiers and registered keys, always calls the next hook and
queues application callbacks. Hook delivery failures fault the registration.

An active tray popup remains owned until native menu tracking returns.
`DisposeAsync` first closes admission and posts cancellation to that service's
broker; its UI callback ends the owned native menu before queued teardown.
The private cancellation message carries a process-scoped, nonreused broker
identity, so a recycled window handle cannot cancel a replacement broker's menu.
Synchronous disposal while a native tray menu is active is rejected.

Clipboard supports text, UTF-8 HTML, images and explicit clear. Windows uses
Unicode, CF_HTML and DIBV5 with bounded asynchronous open retries. Native
clipboard writes replace existing formats; failure after `EmptyClipboard`
cannot restore old contents. Image buffers own tightly packed straight RGBA8
pixels. Windows WIC decodes PNG with a 64 MP limit; ICO frame selection and DIB
pixels use the shared managed decoder. Known-folder queries do not create directories.

Image decoding accepts PNG and ICO. The shared ICO selector chooses the largest
directory frame, breaking equal-area ties by bit depth, and validates input bounds.
Decoded dimensions must match its directory. Managed DIB decoding accepts
40/52/56/108/124-byte headers, 1/4/8-bit palettes, BGR555, BGR24, BGRA32,
16/32-bit contiguous nonoverlapping bitfields and RLE4/8. Unknown headers or
compression fail explicitly. DIB rows, palette and any present AND mask must
fit the payload; an absent AND mask is accepted. Channel scaling rounds to the
nearest RGBA8 value. A present AND mask overrides alpha even for BGRA32 pixels.
Uncompressed negative-height rows and masks share the same orientation;
compressed rows must be bottom-up. RLE pixels start with opaque palette entry
zero, and the AND mask supplies transparency. These policies deliberately
correct the pinned decoder's RLE alpha and negative-height mask quirks.
An RLE `sizeImage` of zero uses the consumed end-of-bitmap marker to locate
the AND mask; a nonzero value bounds the compressed extent explicitly.
The header and RLE layouts follow Microsoft's [DIB documentation](https://learn.microsoft.com/en-us/windows/win32/api/wingdi/ns-wingdi-bitmapv5header)
and [bitmap compression specification](https://learn.microsoft.com/en-us/windows/win32/gdi/bitmap-compression).

Linux PNG frames use the public libpng 1.6 simplified API. This requires
`libpng16.so.16` directly (also a GdkPixbuf dependency on the supported Linux
baseline). The complete-image read rejects incomplete PNG scanlines that
GdkPixbuf's progressive loader can accept. Returned RGBA storage is bounded to
256 MiB. Untagged 16-bit PNG samples are interpreted as sRGB; tests cover exact
RGBA, palette transparency, Adam7, 16-bit samples and BMP/PNG ICO frames, not
every color-profile variant. ABI declarations follow the public `png_image`
version 1 layout in the [libpng documentation](https://www.libpng.org/pub/png/libpng-manual.txt).

macOS PNG decoding reads numeric straight-alpha samples through
`NSBitmapImageRep.getPixel`, preserving low alpha and transparent RGB rather
than drawing into a premultiplied bitmap. Its retained native bound is 16 MP
and 32768 pixels per dimension. Windows and macOS also validate decompressed
PNG row lengths, filter values and Adam7 pass extents before OS decoding;
this is not a CRC/chunk-order validator or full PNG conformance check. Exact
synthetic tests cover untagged samples, not every embedded color profile.

The .NET host can present **Open With** on Windows and Linux. Given an
`IDesktopServices services`, a desktop window and a trusted absolute file path:

```csharp
if (services is IOpenWithDialog chooser)
    await chooser.ShowOpenWithDialogAsync(filePath, (INativeWindowHandle)window.Host);
```

Pass one existing file. Relative paths, directories and URLs are rejected.
The parent is optional. `beforeAdmission` cancels a queued request. Once the OS
takes over, use the dialog's Cancel button. A normal return includes dismissal
and does not prove that another app opened the file. Windows uses
[SHOpenWithDialog](https://learn.microsoft.com/en-us/windows/win32/api/shlobj_core/nf-shlobj_core-shopenwithdialog)
with `OAIF_EXEC`. GTK uses [GtkAppChooserDialog](https://docs.gtk.org/gtk3/ctor.AppChooserDialog.new.html)
and [GAppInfo.launch](https://docs.gtk.org/gio/method.AppInfo.launch.html) on confirmation.
The SDK does not register a default handler or expose a guest endpoint.
Windows and Linux reject `MenuAction.Services`, `HideOthers` and `ShowAll`.

Windows file dialogs support single/multiple files and folders, and save paths;
message dialogs return typed button roles and accept optional role-specific
labels. Labels must be nonblank, NUL-free and correspond to a configured button.
Native user dismissal differs from caller cancellation. Cancellation retains
the dialog until native Show returns and retries readiness-scoped cancellation;
the same retained dialog's IOleWindow supplies the synchronous close fallback.
Shell validation prompts are closed only through that dialog's active-popup
ownership chain, on the same UI thread, before closing the root dialog.
Queued parents are revalidated before showing, and destruction of a live modal
parent cancels its owned dialog. Public and Templates use native known folders;
AppLog requires an application identity and resolves its scoped log directory.
Executable and Font mean user installation directories, not the running binary's
directory or a system font inventory; Windows explicitly rejects both.
Generated unique COM wrappers
are released with finalization suppressed before their explicit final release.

Notifications require the caller's own registered application identity and OS
permission. A successful receipt means OS submission; it does not establish
visible delivery or audible playback. `Sound` selects Default, Silent or Named;
only Named accepts `SoundName`, a path-free ASCII token of at most 128 characters.
Windows accepts its system-event names (for example `Mail` or
`Notification.Mail`) and rejects unknown names rather than falling back. Linux
sends the standard sound-name/suppress-sound hints; Named requires the server's
sound capability, while Silent remains valid without it. The server and user
settings can still suppress or ignore presentation requests.

Linux also accepts a bounded `IconName` theme token or an owned `Icon` RGBA image,
mutually exclusive and at most 256 by 256 pixels. Images use standard image-data
and require advertised image support; no arbitrary paths or URLs are accepted.
Other platforms reject these custom icon options. macOS Named sound is restricted
to supported audio assets inside the running app bundle, shorter than 30 seconds.
Its `ForegroundPresentation` defaults to Banner and requests the configured sound;
Silent suppresses foreground presentation. Hosts that want silent macOS sounds
must now set `Sound = NotificationSound.Silent` explicitly. The foreground
delegate tracks live service owners, forwards foreign notifications, and restores
the prior delegate only while it still owns the slot. Per-request foreground
policy survives the submitting service's disposal while that broker remains
installed. After the last service releases it, the host's restored delegate
controls any requests still queued in the OS. Notification activation is
not provided by these options. All macOS consumers need the matching Apple ABI 9.
Linux tray, notifications and Wayland global shortcuts depend on the relevant
session services; Wayland shortcut registration is asynchronous and may require
user consent. macOS services require the main thread and matching Apple shim.
Linux tray menus show their prepared GTK subtree before publishing it to
AppIndicator, including replacements and graph changes. The private X11
[interaction checks](../../tests/NetWiv.Desktop.Linux.Services.Tests/README.md)
exercise actual owned-panel selection and watcher recovery. The adapter uses
its own AppIndicator subclass to disable legacy GtkStatusIcon/XEmbed fallback,
which reproduced a passive-to-active recovery critical in the unmodified native
class. The Ayatana backend requires a StatusNotifier host and checks the
0.5.90 public class ABI before overriding the subclass fallback slot.
For explicit XEmbed interaction, GTK shutdown and Unity launcher indicators,
see [Linux integration](../../docs/desktop-linux-integration.md).

On AppKit, call `MacDesktopServices.SetDockProgress(new(TaskbarProgressState.Normal, .5))`
on the UI dispatcher to display progress on the application icon. Indeterminate
shows a striped track, Paused uses orange and Error uses red. The service
respects existing Dock tile ownership. Sending None or disposing the owning
service restores the default icon. Window-scoped progress, selected-edge drag
and cursor confinement remain unsupported. Use the native window border for
resizing. Relative pointer locking has separate semantics and must be selected
explicitly.
Each platform's test project records its own validation boundary; a Windows
pass does not establish Linux or macOS GUI acceptance.

The implementations are newly authored against native OS interfaces; upstream
Rust service implementations were not copied. Principal Windows ABI references:

- [Menus and accelerators](https://learn.microsoft.com/en-us/windows/win32/menurc/menus)
- [Notification icons](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ns-shellapi-notifyicondataw)
- [Low-level keyboard hooks](https://learn.microsoft.com/en-us/windows/win32/winmsg/lowlevelkeyboardproc)
- [Clipboard ownership](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setclipboarddata)
- [CF_HTML](https://learn.microsoft.com/en-us/windows/win32/dataxchg/html-clipboard-format)
- [File dialogs](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ifiledialog)
- [TaskDialog buttons](https://learn.microsoft.com/en-us/windows/win32/api/commctrl/ns-commctrl-taskdialog_button)
- [WIC](https://learn.microsoft.com/en-us/windows/win32/wic/-wic-about-windows-imaging-codec)
- [Known folder identifiers](https://learn.microsoft.com/en-us/windows/win32/shell/knownfolderid)
- [Toast audio](https://learn.microsoft.com/en-us/uwp/schemas/tiles/toastschema/element-audio)
- [Desktop notification hints](https://specifications.freedesktop.org/notification/latest/hints.html)
- [Apple notification sound](https://developer.apple.com/documentation/usernotifications/unnotificationsound)
