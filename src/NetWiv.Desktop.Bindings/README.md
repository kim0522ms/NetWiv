# Desktop guest bindings

`NetWiv.Desktop.Bindings` registers the owned `desktop.*` endpoints used by
`createDesktopApi(client)` from `@netwiv/desktop`. It references the independent
desktop runtime and services only. JSON metadata is source generated.

```csharp
var bindings = new DesktopGuestBindings(new DesktopBindingOptions
{
    ApplicationName = "My app",
    ApplicationVersion = "1.0.0",
    CreateServices = dispatcher => new WindowsDesktopServices(dispatcher)
});
bindings.Register(builder.Endpoints);
builder.Lifecycles.Add(bindings);
builder.Permissions.AllowLocal("desktop.app.info");
builder.Permissions.AllowLocal("desktop.window.title");
```

Select the target OS service factory in trusted application composition. No
factory is installed implicitly. Unsupported service calls fail. Endpoint
registration never grants permission; every endpoint, including streams and
resource disposal, requires its own explicit grant.

The guest API includes application identity and authorized window discovery,
window state and mutation, WebView navigation/history/zoom/devtools, window and
named event streams, RGBA images and binary pixel streams, native menu and tray
resources, and explicitly configured application directories. Per-platform
capabilities remain observable through window, WebView and service queries.
Application monitor queries and show/hide operations have separate endpoint
grants. Restart additionally requires a trusted `DesktopBindingOptions.RestartPlan`
and an application restart handler; the guest cannot select an executable or
arguments. WebView browsing-data deletion reports its supported kinds and affects
all views that explicitly share the same browser context.
Optional interactions expose their own window capability mask: cursor changes,
hit testing, move/resize drags, attention, taskbar progress, badges, workspaces,
title-bar styles and native owner relationships. Both the target window and its
proposed owner require directional window access. Guest requests cannot contain
OS handles. Drag operations may require a current native pointer gesture.
WebView appearance and print-dialog capabilities are queried separately. A
successful print call means the native dialog request was submitted; it does
not assert that the user printed anything.

The `desktop.window.cursorConfinement` stream requires its own grant, an
opted-in host window and the `CursorConfinementRequest` capability. Only the
.NET host can select `WindowOptions.EnableCursorConfinement` at creation.
The stream exposes Pending, Active and Released transitions. Cancellation,
navigation and document revocation dispose the native request. The existing
immediate `desktop.window.cursorGrab` grant is independent.

An omitted window ID means the authenticated caller's window. Cross-window
access requires an exact directional entry in `WindowAccess`, in addition to
the endpoint permission. Guest IDs never establish the caller's identity.
Arbitrary script evaluation and native pointer access are not guest endpoints.

`createWindow` additionally requires `desktop.window.create` and an exact
`WindowAccess` entry for the requested ID. Creating a window does not add grants.
Created windows belong to the application; navigating the creator leaves them
open. `createWebView` requires its separate grant and an authorized parent. Child
views belong to that parent and survive creator navigation, then close with the
parent. Each parent admits at most 32 children, including pending creation and
reparent reservations. Failed requests release their reservations. Created IDs
use at most 128 ASCII letters, digits, dots, underscores or hyphens.

Creation accepts URL, title, dimensions and visibility as applicable. Browser
profiles, contexts, local paths, native callbacks and handles remain trusted
`CreationWebView` configuration. Explicit URLs allow only http, https or netwiv
without credentials. `webview()` defaults to the authenticated exact view;
`webview({ webViewId })` selects an exact view and `webview(windowId)` selects a
window's primary view. Supplying both IDs fails. Every operation resolves the
view's current parent, including bounds, visibility, reparent and child close.
Reparenting requires access to both source and destination and revokes the old
document's resources and subscriptions. Closing a primary view uses window close.
Native creation completion does not promise that the new page has connected to
the bridge. Native layout and lifetime controls work before its first document
commits. Selected native controls capture the exact view and parent, including
an ownership generation that rejects reparent transitions and moves back to an
earlier parent. Target-page navigation preserves native-object ownership; caller
navigation still revokes the caller's queued work.

Window creation also accepts `initiallyFocused` and `focusable`, both defaulting
to `true` to preserve existing guest startup behavior. Initial focus is a one-time
best-effort activation/browser-entry request; ineligible windows do not defer it.
`focusable` controls future focus acquisition independently of enabled state and
does not force an existing focus owner to blur. Runtime `window.setFocusable`
requires its separate `desktop.window.focusable` grant, the target window's
`WindowCapability.Focusable` support, and ordinary directional window authority.
Its queued work retains the exact target lifetime and caller document lease.
The observed snapshot's `focusable` is nullable when native state is unreported.
Child creation accepts `initiallyFocused: true` as a one-time entry request within
an already eligible active parent; its default remains `false`. These creation
fields use the existing window/child creation grants and add no window access.
Unsupported nondefault policies fail before native creation rather than changing
the defaults or silently discarding the requested policy.

Resource tokens are random strings scoped to an immutable WebView identity and
document epoch. Copying a token does not transfer ownership. Navigation,
authority revocation and lifecycle teardown release native owners. Each document
can hold at most 128 resources and 16 MiB of image pixels. Image input is limited
to 512 KiB. Each menu has at most 256 nodes and eight nested submenu levels.
Each menu or tray resource owns its service lifetime independently. A window and
the application menu placement each admit one guest menu attachment; another
resource must wait for explicit detachment or owner cleanup.
Native service admission is limited to 128 active or pending cleanup owners
across the application. Closing a resource awaits its asynchronous native
cleanup; pending cleanup keeps its admission slot. Navigation detaches resources
immediately and shutdown drains their cleanup before stopping the native pump.
Cleanup failures remain observable at shutdown, including resources already
removed by a guest or navigation.
Pixels charged to a removed resource remain in the document budget until its
native asynchronous cleanup reaches terminal completion, even when the guest
cancels its close reply. Duplicate and failed closes never refund that charge.

Streams use the desktop protocol's bounded credit flow. Event producers retain
at most 32 items per subscription; a slow consumer receives a terminal failure
after overflow. Named event payloads are limited to 16 KiB and each document can
have at most 32 named subscriptions. Cancellation and resource disposal release
event handlers. An admitted native mutation is not undone by cancellation.
Menu icons accept owned image tokens and retain their immutable pixels when the
image token is closed. Retained menu/tray pixels remain charged to the document
budget. Tray rectangle queries return `null` when native geometry is unavailable.
Clipboard clearing requires its separate endpoint grant and advertised service
capability. Known-directory queries likewise require `desktop.path.knownDirectory`;
the application identity for app-scoped directories comes from trusted
`DesktopBindingOptions.ApplicationId`, never from guest arguments.
Pure `path.join`, `normalize`, `resolve`, `relative`, `dirname`, `basename`,
`extname`, `isAbsolute` and `separators` calls each require their own grant.
They use the host OS path syntax without reading or writing files. Normalization
preserves relative paths; `join` normalizes joined fragments. `resolve` combines
fragments using .NET rooted-path rules and resolves against the stable absolute
`PathBaseDirectory`, which defaults to `AppContext.BaseDirectory`. Relative-path
queries use that same base. No operation infers a changed process working
directory or grants filesystem access. `extname` includes the leading dot and
`isAbsolute` means fully qualified, following .NET `Path` semantics.
Message and file dialogs require their own endpoint grants and use the
authenticated or explicitly allowed native parent window. Message options retain
custom button labels; `OpenFolders` returns all selected folders. Cancellation
and document revocation are forwarded to the native dialog operation. The
dialog service is released after the operation terminates.

Clipboard text, HTML and image reads/writes each require their own endpoint
grant and advertised capability. Written text and HTML are limited to 512 KiB
UTF-8. Read images become ordinary document-owned image tokens, and writes
accept only tokens owned by the current document. Reads release their service
after completion. Writes share an application-owned service so committed native
clipboard selections survive caller navigation and transient reads. Explicit
clear or a later write replaces that selection; shutdown releases its owner.
Notification requests accept title/body, `sound` (`Default`, `Silent` or `Named`)
and a required `soundName` only for `Named`. Sound and theme icon names use at
most 128 ASCII letters, digits, dots, underscores or hyphens, excluding `.` and
`..`; paths and URLs are not accepted. Defaults retain native default sound and
macOS foreground banner presentation. macOS `foregroundPresentation: Silent`
is explicit; a nondefault foreground presentation fails on other platforms.
Linux accepts one `iconName` theme token or a document-owned `imageToken` whose
immutable pixels are at most 256 by 256. Icons fail on unsupported platforms.
The notification route never decodes inline image bytes or accepts a filesystem
path, URL or guest application identity. The trusted host supplies `ApplicationId`.
A notification receipt confirms OS submission and does not promise visible
delivery or playback; missing named resources and unsupported combinations fail.
The bindings retain one application-owned notification service across receipts
and document navigation so asynchronous foreground delivery keeps its native
presentation owner. It is independent of other service resources, counts toward
the shared native-owner limit, and is released and awaited at application stop.

`registerShortcut` requires a semantic key and named modifiers, a separate
endpoint grant and native activation capability. The native parent must be the
authenticated or explicitly allowed window. The resulting opaque resource owns
the registration and service; `shortcuts.events` has its own grant and bounded
queue. Release events occur only when the platform advertises support. Resource
close and document revocation detach handlers and unregister, even if the
consumer has stopped granting credit. A native registration that completes
after caller revocation is disposed before publishing a token.

Menu items expose semantic `action` values and `menu.capabilities` reports the
platform's supported actions. Unsupported actions fail before changing the
committed graph. `attachApplication` additionally requires its separate grant
and the caller's window in trusted `ApplicationMenuSources` (empty by default).
This document-owned global attachment detaches when its document is revoked.

The native role set also includes `Fullscreen`, `Services` and `BringAllToFront`
when supported by the platform. An `About` item can carry optional `about`
metadata: name, version, shortVersion, authors, comments, copyright, license,
website, websiteLabel, credits and an owned image `iconToken`. Authors are copied
into an immutable list, credits remain plain text, and the icon is at most
256 by 256 pixels. Short fields are limited to 256 UTF-16 units, long text fields
to 16384, the website to 2048, authors to 64 entries, and total text to 65536.
Websites allow only absolute HTTP(S) URLs without credentials. Metadata is valid
only on an About leaf. Creation never opens a link or panel and grants no opener
authority; native link opening requires an explicit user click. Raw pixels,
native handles and external icon paths are not guest metadata fields.
Row and About icons share the same distinct-image accounting. Their immutable
pixels survive token close and stay charged while an exact native popup or About
panel snapshot still retains them, including same-node state replacement.

Menus support root/submenu `setItems`, indexed `insert`, subtree `remove` and
direct-child `reorder`. IDs stay unique within the live graph; reordered IDs must
be a complete permutation. New shapes and native projections are prepared before
commit. Failed preparation preserves the prior graph and releases created nodes.
Tray creation can declare a menu, and `tray.setMenu` atomically replaces it or
removes it with `null`. State updates and repeated replacements have no lifetime
mutation allowance. Each current graph retains the 256-node/eight-level bounds.
An active native popup can retain one prior graph (at most 256 additional nodes);
its distinct pixels remain charged to the document budget. Another structural
edit retries reclamation and fails while that popup remains open. Closing the
popup permits the next edit; owner cleanup closes it and releases both graphs.
Activation matches exact current native node identity, so a prior popup cannot
activate a replacement that reuses the same guest ID.
`menu.capabilities` reports popup support; popups require their own grant and an
authorized native parent, with an optional physical screen anchor.

Tray pointer events expose native button/state, screen position and optional icon
rectangle through a separate bounded stream. Query per-icon interaction support
before requesting optional menu policies, pointer tracking or keyboard behavior.
Pointer and menu activation streams each require explicit grants and detach on
resource close or document revocation. Unsupported optional interfaces fail;
the guest API does not infer support from a tray icon's existence.

On Windows, `desktop.getFilePath(file)` needs the explicit
`desktop.webview.getFilePath` grant. WebView2 must support additional objects
and the browser `File` must have a native backing file. Only grant this to
trusted documents that need local paths. A path grants no filesystem access.
Native drop handlers can use `DesktopWindow.FileDrag` to observe the source view,
its local logical `Position` and the parent-relative logical `WindowPosition`
on Windows and Linux.

The trusted host can call `bindings.EmitAsync(name, value, metadata)` with
static `JsonTypeInfo<T>`. It defaults to app scope. Supply an explicit window
or WebView target for narrower delivery. The guest can use
`desktop.events.listen<EventPayloads['progress']>('progress', { scope: 'App' })`.
The 16 KiB payload limit and document subscription lifetime apply to host events.

Named events have three separate scopes: `Window`, `WebView` and `App`. A
listener always belongs to its authenticated document; it cannot subscribe as a
different window or view. Window emissions default to the caller's window, and
WebView emissions default to the caller's exact view. Explicit WebView targets
are authorized against their current parent when emission executes. Reparenting
or navigation invalidates old document subscriptions and queued deliveries.

```ts
const subscription = desktop.events.listen('saved', { scope: 'Window', once: true });
await subscription.ready;
const result = await desktop.events.emit('saved', { value: 1 });
for await (const event of subscription) console.log(event.payload);
await subscription.unsubscribe();
```

`ready` resolves only after native registration. It rejects if permission is
denied or the document closes before registration. `unsubscribe`, iterator
`return`, an aborted signal and leaving `for await` release the subscription.
`once` retires on the host before its first event is enqueued, even when the
consumer has no credit. The convenience `events.once` returns one event and
always closes its iterator; use a subscription's `ready` when ordering a local
emission after registration matters.

App emission additionally requires the source window in trusted
`ApplicationEventSources` (empty by default). It fans out only to app-scoped
listeners in the source's own window or exact `WindowAccess` recipients. It does
not acquire authority over every application window. `emit` returns the actual
authorized subscription count in `delivered`; each event includes its resolved
target. Events in one scope do not spill into another scope.

The executable checks are in `tests/NetWiv.Desktop.Bindings.Tests`; execute both
the managed build and a published NativeAOT build. They exercise the real
document IPC path with headless hosts and owned test services. Interactive OS
menu, tray and WebView acceptance requires the corresponding platform smoke.
