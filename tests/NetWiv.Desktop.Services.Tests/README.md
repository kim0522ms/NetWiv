# Desktop service checks

```powershell
dotnet run --project tests/NetWiv.Desktop.Services.Tests
dotnet run --project tests/NetWiv.Desktop.Services.Tests -- --native --shell --dialogs
dotnet publish tests/NetWiv.Desktop.Services.Tests -c Release -r win-x64 -p:PublishAot=true
& tests/NetWiv.Desktop.Services.Tests/bin/Release/net8.0/win-x64/publish/NetWiv.Desktop.Services.Tests.exe --native --shell --dialogs
```

`--images` runs the shared synthetic PNG/ICO decoding checks through the actual
Windows services. Run it on both managed and freshly published NativeAOT
executables. It checks exact RGBA pixels, frame selection, DIB formats and
malformed input without opening dialogs or changing the clipboard. PNG tests
cover the declared sample formats and scanline validation, not complete PNG
conformance or every embedded color profile.

`--about` adds actual owned Windows About TaskDialog checks. Run the managed
apphost executable (with its Common Controls v6 manifest) and the freshly
published NativeAOT executable. The checks accept native OK with typed metadata
and an owned HICON, revoke a queued disabled command, mutate/detach a live panel's
graph while retaining its original icon budget, close its parent and await active
or not-yet-admitted service shutdown. They assert zero retained pins at terminal
cleanup. The synthetic checks establish native submission and lifetime, not
visual typography or icon appearance. The GTK Services fixture always runs its
owned About checks, including native metadata/logo readback, disabled command
rejection, retired image charge, parent closure and service teardown.

The default run checks shared/repeated menu graphs, disabled ancestors,
cycle/session rejection, transaction rollback, callback disposal,
retired graph reclamation and alias/native-reference rejection, popup snapshot
retention after mutation, queued stale activation rejection, repeated replacement
bounds and failure/shutdown release; it also checks clipboard
retry behavior, UTF-8 CF_HTML offsets, DIB pixel conversions and custom label
validation, tray registration failure/retry state and Version 4 signed-coordinate
decoding. Application/window slot-ownership collision, rollback and stale-owner
release, plus logical-pin cleanup after a consumed AppKit status-release error,
are tested through deterministic managed paths; these do not establish Apple
native execution.
Notification checks also validate default/silent/named sound XML, supported
Windows event tokens, malformed options, image bounds and explicit unsupported
platform options. Native Windows preparation creates silent/named toast objects
without submitting or playing them. The Linux private D-Bus fixture verifies
typed sound hints, theme icons, exact image-data bytes and capability rejection
before submission; its protocol peer is not a visible or audible presenter.

`--native` exercises actual HMENU state/icons, automatic accelerator
registration, cross-service stale-command isolation, destruction cleanup,
queued commands disabled by an item or ancestor, distinct shared-alias path
admission in the same and different windows, enabled-alias accelerator routing,
native Hide visibility on only the admitted fixture window and disabled-path rejection,
RegisterHotKey conflict rollback, native keyboard-hook installation/removal,
WIC synthetic image decoding and native notification XML preparation. Keyboard
press/release ordering is supplied to the hook state machine synthetically.
Forced GC checks delayed native ownership cleanup.

`--shell` creates only an owned temporary tray icon, updates its pixels and
visibility, queries its rectangle, tests clicks, then removes only that icon
before sending TaskbarCreated. Explorer is never stopped. Version 4 callback
tests preserve button down/up, keyboard/context activation, pointer
enter/move/leave and disposal from a callback, and reject events queued before
hide/restore. These remain synthetic shell callbacks, not physical input.
Popup policy checks send selection keys only after Windows reports the fixture
broker as the native menu owner. They verify returned commands, reject a stale
broker cancellation identity, and dispose from a worker while a native popup is
open. Cross-service tray IDs prevent an old callback activating a replacement.
An exact fixture broker subclass also replaces the tray graph while its popup
is observed open, checks that its old snapshot blocks reclamation, then reclaims
after native completion before a stale queued activation can be delivered.
`--dialogs` opens
owned native dialogs on a fixture STA and cancels all five file kinds and a
message dialog. It accepts synthetic file/folder/save selections, checks both
multiple-file and multiple-folder results, typed message-button results and
custom labels, caller cancellation versus user dismissal, queued destroyed
parents, destruction of active modal parents, owner shutdown
and concurrent asynchronous disposal. An invalid synthetic folder selection
must expose an actual dialog-owned validation prompt before token cancellation
is tested. Native automation targets only the
fixture thread and an exact random dialog title. Multiple-folder selection uses
UI Automation scoped to that dialog's shell-view subtree and the two fixture
names; no desktop-wide automation query is performed. Save selection does not write
a file. Temporary fixtures are removed by the test.

These checks do not read, write or clear the user's clipboard, submit a user
notification or inspect user files. Clipboard byte encodings are tested in
memory; notification tests prepare native objects without displaying them.
Real clipboard exchange, physical keyboard activation, WebView-focus/IME,
menu pointer/keyboard navigation, visual button text and tray appearance need
separate acceptance. Synthetic native messages establish dispatch and lifetime
behavior, not physical input or an actual Explorer restart. Linux and macOS
native tests live in their separate service test projects.

`--clipboard-private` is a separate opt-in Windows native ABI fixture. Run the
published managed self-contained and freshly published NativeAOT apphosts. It
starts the same absolute apphost as a hidden child, creates a new noninteractive
window station and desktop, and verifies both identities before any clipboard
call. Creation or isolation failure is a failed gate with no fallback. The
station uses exclusive creation with a random name, or exclusive OS naming only
when named creation is denied. It never requests elevation or opens an existing
station, even if that prevents execution under the current token.
child checks only synthetic UTF-16, CF_HTML and DIB payloads, real clipboard
contention/retry/cancellation, producer disposal and explicit clear. It does not
open, read, back up or replace the user's clipboard and does not use OLE data
objects. Cleanup clears only the private clipboard before restoring the borrowed
process station/thread desktop and closing its own native objects. These checks
establish private noninteractive Win32 behavior, not clipboard exchange with an
interactive desktop application.
