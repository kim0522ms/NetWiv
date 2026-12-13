# NetWiv Apple interop shim

This arm64 macOS 12+ Objective-C shim forwards AppKit/WebKit delegate methods,
copies WebKit response bytes into `NSData`, contains exceptions from task progress
methods, and exposes C ABI version 9. Endpoint decoding, authorization policy,
document authority and scheme-task ownership live in .NET. The native binary
reply adapter holds only its exact view's transport lease and two frame copies.
ABI 9 adds retained request streams for WKURLSchemeTask, with bounded reads
off the AppKit thread. It also configures page scripts, zoom keys and Safari
inspection for each WKWebView. Rebuild both shim variants when upgrading.

ABI 8 adds terminal navigation-failure forwarding for the exact active
`WKNavigation`. Superseded navigation and explicit Stop callbacks do not revoke
the surviving document. A failed provisional load preserves the authority of
the still-authenticated committed DOM until a real replacement commits; an
initial unauthenticated or committed-load failure closes the view. Queued
failure cleanup also checks the native navigation-admission/start generation,
so it cannot close a newer provisional load before that load commits.

Framework maintainers build the shim on macOS with the Apple SDK:

```sh
sh native/netwiv-apple/build.sh
dotnet build tests/NetWiv.Desktop.MacOS.Smoke
dotnet run --project tests/NetWiv.Desktop.MacOS.Smoke
dotnet run --project tests/NetWiv.Desktop.MacOS.Services.Tests -- --native
sh tests/NetWiv.Desktop.MacOS.Services.Tests/run-native-notification-tests.sh
sh tests/NetWiv.Desktop.MacOS.Services.Tests/run-native-menu-tests.sh
sh tests/NetWiv.Desktop.MacOS.Services.Tests/run-native-menu-tests.sh --foreign-services
sh tests/NetWiv.Desktop.MacOS.Smoke/run-native-focus-tests.sh
sh tests/NetWiv.Desktop.MacOS.Smoke/run-native-binary-tests.sh
sh tests/NetWiv.Desktop.MacOS.Smoke/run-native-navigation-tests.sh
dotnet run --project tests/NetWiv.Desktop.MacOS.Smoke -- --focus-policy
dotnet run --project tests/NetWiv.Desktop.MacOS.Smoke -- --binary-replies
dotnet run --project tests/NetWiv.Desktop.MacOS.Smoke -- --navigation-failures
dotnet run --project tests/NetWiv.Desktop.MacOS.Services.Tests -- --images
dotnet publish tests/NetWiv.Desktop.MacOS.Smoke -c Release -r osx-arm64 \
  -p:PublishAot=true -o artifacts/apple-smoke-aot
artifacts/apple-smoke-aot/NetWiv.Desktop.MacOS.Smoke
dotnet pack src/NetWiv.Desktop.MacOS -c Release
```

The native build uses ARC and system Apple frameworks. It targets only arm64
and has no Rust dependency. Build output is
ignored. `NetWivAppleLibraryPath` can point at a separately built dylib.
Packing fails if the shim is absent. Ordinary package consumers receive the
prebuilt `runtimes/osx-arm64/native/libnetwiv-apple.dylib` and invoke neither
clang nor Cargo. Cross-platform managed source builds can run without the shim.

The backend supports shared ephemeral website data stores and named persistent
OS-managed stores on macOS 14 or later. Persistent stores require an application
identity; the profile identifier is scoped to that identity. Custom profile
directories, language overrides and additional browser arguments are unsupported.
On macOS 14 or later, a context can use an HTTP CONNECT, HTTPS CONNECT or
SOCKS5 proxy. Run `--proxy-routing` to check HTTP CONNECT and SOCKS5 page
loads and the start of a TLS handshake to an HTTPS proxy. On macOS 13.3 or
later, enable `DevTools` to permit inspection from Safari's Develop menu.
There is no direct inspector control through private WebKit APIs.
The managed adapters expose window state and geometry, child webviews with
reparenting, monitors and activation, browsing-data removal, public cursor and
window interaction APIs, webview appearance and the AppKit print dialog.
Child document refresh has a five-second deadline. Timeout retires the matching
activation generation before returning failure, so an unresponsive renderer
cannot hold the managed ownership gate indefinitely or activate from a late
acknowledgement. Native callback owners remain retained until completion or
normal close quiescence.
Current-monitor queries use the live NSWindow screen association; point queries
use the same physical monitor rectangles returned by enumeration.
Unsupported operations, such as pointer confinement and interactive resize
from a selected edge, throw explicitly.

Services include AppKit application/window/context menus and roles, status
items, Carbon shortcut press/release, pasteboard text/HTML/RGBA images, image
decoding, open/save/message dialogs, application directories and notifications.
The Fullscreen menu action checks the exact live native window and preserves its
Enabled/Focusable admission policy. BringAllToFront uses AppKit's application
window ordering action. A main menu may contain one Services role; AppKit owns
the contents of one plain process-owned submenu. AppKit can retain its first
Services registration for the entire process; constructor/disposal symmetry must
not assume that clearing or replacing that registration succeeds. NetWiv installs
its one menu only into an initially empty slot and checks the exact OS readback.
A foreign registration is rejected before the main menu changes. Prepared graphs
hold empty placeholders; committing an active main menu moves the process menu
from the old role item to the new one, with both placements restored on failure.
Detaching a graph restores its placeholder. The registered native menu remains
until process exit, has no managed callback, document/root owner or PixelBuffer,
and is reused across service disposal and recreation. An old attachment never
detaches a new owner's borrowed placement.
Services is unsupported in context and tray menus, including later mutations of
an attached tray graph.
Typed About metadata uses an owned AppKit panel: Name and Icon replace
the bundle defaults, ShortVersion supplies the marketing version, and Version
supplies the build version. Authors, Comments, Copyright, License and Credits are
plain-text attributed credits. Website is a user-clickable HTTP/HTTPS link with
an optional label; it is never opened while preparing the menu. Fields omitted
from the native option dictionary retain bundle defaults. Plain attributed text
and an explicit HTTP/HTTPS link are used, without HTML or RTF parsing. The exact
snapshot and previous icon remain retained until the panel closes, even after
menu metadata changes. Parent-window closure and service disposal close the
owned panel before releasing its snapshot; no process-global About panel is used.
This differs
from platforms which show the common combined version string in one text field.
Notifications require a matching application bundle identity and explicit OS
authorization. Sound can use the default, silence, or an app-bundle AIFF/WAV/CAF
asset with a supported PCM/IMA4/u-law/a-law format and duration below 30 seconds.
Named sounds fail before submission when their asset cannot be validated. A
process-wide delegate tracks live service nonces and a random process-origin
marker, applies foreground banner or silent presentation only to its marked
notifications, forwards foreign callbacks, and restores the previous delegate
only while it still owns the delegate slot. A queued notification retains its
foreground policy after its submitting service is disposed while the broker
remains installed. After the last service releases the broker or the process
exits, NetWiv no longer overrides foreground presentation.
Dialog teardown waits for OS completion while the AppKit loop
can still process callbacks. A separate main-queue wake path handles cleanup
when the bounded managed dispatcher rejects work.

Status-item interaction uses a public `NSTrackingArea` for enter/move/leave,
documented button target-action for left down/up, and an application-local
`NSEvent` monitor restricted to the exact status button for right/middle events.
Pointer coordinates and the status rectangle are captured before native ingress
returns, converted through AppKit screen/backing APIs using the same physical
bottom-left desktop axes as monitor enumeration. All three click-menu policies
are supported. Keyboard activation is not advertised. Cleanup disables pointer
forwarding before removing tracking, the local monitor and the status item.
Queued interactions carry the icon's visibility and menu ownership generation;
hide/re-show, replacement and removal retire older events. Async service disposal
closes event admission before scheduling native menu cancellation in AppKit's
tracking run-loop mode, allowing queued cleanup to resume after the popup ends.
Automatic status-item recovery following a system menu-bar service restart has
no implemented public notification path and remains unverified/partial; visibility
is not used as a speculative loss signal.

Request streams and request bodies larger than 16 MiB use a handler-scoped
stream. Responses can transfer a known-length stream or a buffer. Scheme task
delivery is serialized in chunks of at most 64 KiB. More than 256 simultaneous
resource requests and repeated response-header names fail explicitly. A task stopped by WebKit is invalidated immediately;
asynchronous responses compare a managed generation before invoking any task
progress method. WebKit owns task-to-document association: a navigation commit
does not infer which pending task belongs to a replacement document, since its
own main resource may already be pending. Actual stop callbacks, process crash
and window close retire tasks. Teardown disables delegate forwarding before
managed callback roots are freed. JavaScript boolean completion blocks retain
their native forwarding owner and check the currently executing document's
nonce before .NET activates a guest connection. Document-start injection also
captures the immutable `Window.origin`; activation requires a nonopaque origin
matching the native committed source. A CSP-sandboxed local URL therefore does
not inherit local IPC permission from its URL alone. If the engine reports an
opaque origin for a custom scheme, activation fails closed.

Binary delivery uses the public macOS 11+ `WKScriptMessageHandlerWithReply`
API. Each main frame of the exact owned WKWebView has two native raw-frame
slots, admitted through a fair cancellable managed queue. A synchronous native
copy ends the managed byte borrow. Primitive JSON/Base64 string replies avoid
large evaluated JavaScript source; the public API does not promise an `NSData`
or ArrayBuffer reply. The captured Core receiver is bound before application
ready callbacks. A private document-start challenge admits one bootstrap hello,
which returns an independent transport secret, never the Core invoke capability.
Pull tickets and receipt tokens are unpredictable, one-use and tied to the exact
view, document nonce and epoch. Frame origin includes the normalized port.
The receipt releases transport capacity, independently of application stream
consumption credit. Two slots bound native frame copies, not arbitrary messages
already queued within WebKit.

There is no transport acknowledgment deadline: a suspended renderer can keep a
normal stream pending. Request cancellation, navigation, child reparenting,
window close and application shutdown revoke and settle native ownership without
requiring a guest ACK. Late or duplicate receipts cannot release a replacement
frame. Native frame information identifies the handler's binding frame; a
same-origin child borrowing a parent's handler or bridge remains same-origin
delegated authority, rather than proof of the lexical caller's frame.
The maintained native binary fixture deliberately throws from one retained reply
and verifies that remaining replies, frame copies and callback contexts still
quiesce. The managed fixture additionally checks prototype substitution, forged
bootstrap messages, a receipt paused beyond five seconds, independent-view
progress and queued/published cancellation. Each requires managed and NativeAOT
execution separately; minimum macOS 12 execution remains unverified.

Native activation ingress rejects batches above 128 URLs or 1 MiB of aggregate
UTF-8 text before allocating managed copies. The pre-start queue holds at most
32 events, then hands them to the shared ready-aware activation queue after
session start. Overflow fails explicitly; shutdown discards pending ingress.

The smoke uses synthetic HTML and bytes only. It exercises typed JSON/binary
IPC, permission rejection, forged ingress, navigation, a held scheme request
completed after stop, worker UI mutations, an unresponsive child renderer during
reparent/close and explicit shutdown. An unavailable
target exits with status 2. A passing run is required separately for managed and
NativeAOT; compilation does not establish native runtime acceptance. The native
shim build and these synthetic WK/AppKit cases have passed managed and NativeAOT
runs on macOS arm64. The explicitly interactive status-pointer/menu fixture and
startup URL fixture below still require separate execution. macOS 12
minimum-version execution remains a separate gate.

Window focusability controls new key/main-window acquisition independently of
enabled state and does not force an existing focus target to blur.
This is an OS window acquisition policy, not a guarantee about WebKit DOM
`document.hasFocus()` or `activeElement`, and it is not a guest authorization
boundary. Activation uses one public
`NSRunningApplication.activateWithOptions:NSApplicationActivateIgnoringOtherApps` request;
the scoped deprecation suppression preserves explicit foreground acquisition on
newer AppKit versions where the cooperative `activate` request may leave the
application inactive. The native Boolean result is propagated: OS refusal fails
explicit focus immediately and skips key-window/browser entry. An accepted
request still awaits the exact owned-window acknowledgment. There is no activation retry or
heartbeat. Explicit window focus waits for the owned key-window/application-active
event before browser entry, with a five-second deadline and caller cancellation.
Initial activation is a one-time best-effort request after state and visibility are
applied; hidden, minimized, disabled and nonfocusable windows do not defer it.
An initial fullscreen request that cannot activate is rejected. Explicit window
focus requires a visible, enabled, focusable and unminimized window. Programmatic
browser entry requires an already active eligible current parent; child creation
requests it only through the explicit initial-focus overload, and reparenting
does not request focus. Directional browser entry, focus-change observation and
external-drop overrides remain unsupported. Foreground acquisition and primary
browser keyboard entry require a separate active-session GUI gate; native policy
and rejection checks do not establish that positive behavior.
`--focus-policy --active-focus` attempts that additional gate and returns status
2 when the session does not grant foreground activation. The default policy
fixture reports its positive-focus limitation explicitly.

`--focus-entry` exercises public window/browser entry with two owned windows and
sibling webviews, checking native key-window/first-responder state as well as
authenticated DOM focus. Its positive native acceptance remains unverified:
activation can time out before these assertions. A timeout does not establish
whether the session or the backend caused activation to fail. This fixture is
not a default passing gate and does not increase replacement coverage.

The services test defaults to deterministic managed checks for activation bounds
and copies, tray event layout and queued visibility/ownership fences, refresh
timeout and abandonment ordering, state-transition termination, shortcut modifier
identity, dialog-filter validation and focus ownership invalidation between
native activation, key-window acquisition and browser entry. `--native`
adds synthetic AppKit menu/status, Carbon registration/removal, directories and
sheet cancellation. `--native --clipboard` additionally replaces the clipboard
with synthetic text, HTML and image data before reading it back. No native
service test is counted as passed from the default managed-only run.
`--native --without-panels` selects the menu/status/shortcut/directory checks
without opening message or file panels; its output explicitly excludes panels.
The separate native notification assertions use a fake center and synthetic
bundle audio to check the production delegate and content preparation. They do
not request authorization, submit notifications, or play audio.
`--native --tray-interaction` adds an explicitly interactive fixture requiring
real enter/move/leave, left/right/middle button transitions, double-click and
context/primary menu selection. It has been authored but not executed here.
Its final phase leaves a native menu open while a worker disposes its service;
the menu must dismiss and disposal must finish within ten seconds.

The separate `--activation-startup` fixture delays lifecycle handler registration
for two seconds. Bundle the smoke with the synthetic `netwiv-synthetic` URL scheme,
launch it with that argument, then send `netwiv-synthetic://first/` and
`netwiv-synthetic://second/` together through Launch Services during startup.
It requires ordered delivery after registration and closes automatically. This
fixture has been authored for an interactive Apple gate and has not been run.
