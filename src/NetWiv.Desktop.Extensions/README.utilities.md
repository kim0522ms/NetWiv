# Explicit desktop utilities

These utilities replace selected legacy window-state, positioner, localhost and
persisted-scope behavior. They use the independent runtime and have no legacy
plugin/runtime dependency. The host owns configuration, permission decisions and
lifecycle. None registers a guest endpoint or grants a local HTTP document IPC
authority automatically.

`WindowStateStore` uses an existing `ScopedFileSystem` for its JSON file. Call
`RestoreAsync(window, monitors)` after creating a window, then retain the
`WindowStateTracker` returned by `TrackAsync`. Explicitly save/dispose the tracker
before disposing the store. Trackers retain normal logical client size and native
desktop position while minimized/maximized/fullscreen. Synchronous
`LastNormalSnapshot`/`LastSnapshot` retained by the runtime also preserve geometry
when native close discards deferred event callbacks. Begin tracking in normal
state, or provide previously persisted/native-observed normal geometry; maximized
dimensions are never guessed to be the normal bounds.

Restoration reports applied and unavailable fields. Offscreen saved positions
are skipped when no supplied monitor work area intersects the saved bounds.
Geometry restoration first returns the window to normal state; the default also
restores its saved state. Minimized state is restored as normal to avoid reopening
an invisible window. Visibility and decorations require explicit restore flags.
The store uses one owner per file, serialized atomic snapshot updates, a maximum
of 128 window entries and source-generated JSON metadata. Native window mutations
retain their backend's capability/error and cancellation behavior.

`WindowPositioner.Calculate` is a pure operation over a window snapshot and an
explicit monitor. It uses the monitor's work area, converts logical outer size
using the window scale, and supports nine screen anchors and six positions above
or below an explicitly supplied tray rectangle. The default constrains the result
to the work area, including negative desktop coordinates. `MoveAsync` applies the
result through `DesktopWindow`. A compositor without global positioning remains
unsupported; no synthetic success is returned.

`LoopbackAssetServer` binds only `127.0.0.1`, choosing an ephemeral port by default.
Supply an immutable asset handler and its explicit resource origin:

```csharp
await using var server = new LoopbackAssetServer(bundle.HandleAsync,
    new Uri("https://netwiv.localhost/"));
// server.BaseUri is the actual HTTP origin for this server instance.
```

The server validates the exact bound Host and any supplied Origin, accepts GET
and HEAD only, rejects bodies/transfer encodings/authority targets/traversal and
encoded path separators, and maps the validated target to the resource origin.
Request headers are bounded to 16 KiB, each connection has a ten-second deadline,
and active connections are bounded (default 32). Response body/header bounds and
header-injection checks apply before writing. Range requests remain owned by the
asset handler. HEAD preserves representation length and suppresses transfer.
Disposal cancels the accept loop and every accepted request, then awaits them.
The trusted handler must observe cancellation for shutdown to finish. This is an
asset transport, not arbitrary filesystem routing or a privileged HTTP API. Host
validation prevents alternate DNS authorities; local processes can still fetch
the bundled public assets at the exact loopback address.

`PersistedFileGrantStore` intentionally changes the old automatic persisted-scope
restoration policy. Persisted paths are **candidates**, never authority. Trusted
host code calls `RememberAsync` after a selection. Every `RestoreAsync` requires
an explicit asynchronous host decision on the complete record (path, file or
directory kind, permissions, recursion and optional expiry). Expired records are
not offered for approval. Restoration returns approved records for host code to
use with its current scope/lease policy; the store never activates a scope or
creates a guest token. `LoadCandidatesAsync` is an inspection operation and must
not be used as a grant list without the reapproval step. `ForgetAsync` removes a
candidate. There is no implicit dialog subscription or automatic asset grant.

Candidate records are bounded to 256, canonicalized when remembered, and checked
for absolute paths, permission flags and file/directory consistency. Existing
ancestor links/reparse points are rejected before and after host approval. These
path checks do **not** create a race-resistant OS sandbox: entries may be replaced
concurrently. A host requiring stronger authority must use its platform's handle
or bookmark mechanism and the current scope service. The JSON file must stay in a
host-controlled private storage scope; editing it cannot bypass reapproval.

Functional checks are in `tests/NetWiv.Desktop.Extensions.Utilities.Tests` and run
with reflection serialization disabled. Run its managed executable and publish
and execute the NativeAOT executable on the affected target OS. The window tests
use a headless backend, while the localhost tests use real loopback TCP sockets;
neither establishes interactive native desktop acceptance.
