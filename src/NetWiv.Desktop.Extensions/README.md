# Portable desktop extensions

`NetWiv.Desktop.Extensions` uses the independent desktop runtime, .NET I/O and
the SQLite C ABI. It does not reference the old Core, platform or plugin
packages, Rust libraries or upstream guest commands. Registration uses concrete
instances and typed factories, without assembly scanning or reflection serializers.

The host creates scopes and binds endpoints to those specific objects. Endpoint
registration does not grant permission: use the desktop permission policy to
allow each endpoint explicitly. Never accept a root directory, executable path,
environment dictionary or an allowed-origin list from a guest as authority.

```csharp
var plugins = new DesktopPluginRegistry();
plugins.Add(new FileSystemPlugin("workspace", new ScopedFileSystem(
    workspaceDirectory, FilePermissions.Read | FilePermissions.Write | FilePermissions.Watch)));
var host = plugins.Install(builder);
builder.Permissions.AllowLocal("workspace.read"); // Binary stream endpoint.
builder.Permissions.AllowLocal("workspace.watch"); // JSON stream endpoint.
```

Implement `IDesktopPlugin.Register` to register endpoints and singleton factories.
`StartAsync` receives the live desktop session and the service provider. Start
runs after the UI pump starts and before application startup. A partial start is
unwound in reverse order, including the failing plugin. Stop runs every plugin
before disposing instantiated services in reverse creation order, even when one
owner fails. The registry installs once. Factories construct singletons lazily;
cycles fail explicitly. Dispose the returned host if a built app never runs.
An app that uses generated plugin registration calls
`NetWiv.Desktop.Generated.DesktopPlugins.Register(plugins)` before installation.

| Service | Contract |
| --- | --- |
| `ScopedFileSystem` | Existing trusted root, explicit read/write/watch bits, relative paths only, bounded read/write/copy, stat/lstat/size/truncate, limited recursive operations, atomic file replacement |
| `ScopedFileLease` | Owned file handle, serialized position and I/O, bounded read/write/seek/resize, cancellation and awaited disposal |
| `FileWatch` | Disposable single-reader stream; bounded queue and OS watcher errors terminate with an error requiring rescan |
| `JsonStore<T>` | Source-generated `JsonTypeInfo<T>`, serialized read/mutate/write snapshots, failed mutations preserve the prior file, one owner per file |
| `SharedJsonStores` | Host-declared aliases, shared key/value state and leases, optional autosave interval, explicit save failure status, flush on final release |
| `ScopedHttpClient` | Exact HTTP(S) origins; every redirect checked before contact; cross-origin authorization removed; no automatic cookies; bounded upload/response and full-operation deadline |
| `DownloadFileAsync` / `UploadFileAsync` | Raw bounded network/file streams, awaited progress, atomic download publication, redirect attempts and cancellation |
| `ScopedWebSocket` | Exact WS(S) origins, redirects rejected, bounded reassembled messages, serialized sends/receives, abort on cancellation or malformed/oversized messages |
| `ProcessService` | Host aliases resolve fixed executable/cwd/environment, mandatory argument validator, `ArgumentList`, bounded byte output, owned process-tree teardown |
| `SqliteDatabase` | Serialized background execution, typed parameters/results, single statements, bounded rows/result bytes/SQLite value size, interruptible queries, atomic transactions and checksummed migrations |
| `AppDirectories` | App-specific config/data/cache and explicit resource path; nullable runtime directory where no standard app runtime directory is available |
| `DesktopLogger` | Host-selected outputs and message bound; optional stdout/stderr or bounded file rotation; caller-provided entries only |
| `CliArguments` | Explicit long-option and nested-command schema, inherited options, unknown/duplicate errors, values and positional `--` separator |
| `DesktopOpener` | Explicit external URI schemes or a scoped file, open/reveal submission, host-configurable launchers |

The supplied `FileSystemPlugin`, `HttpPlugin`, `ProcessPlugin`,
`JsonStorePlugin`, `SqlitePlugin`, `WebSocketPlugin`, `UtilityPlugin` and
`OpenerPlugin` register independent guest endpoints under their host-chosen IDs.
They grant no permissions. Filesystem reads use the binary stream protocol;
HTTP responses and process output use JSON streams with bounded base64 chunks.
`HttpPlugin.send` yields status, final destination and headers as soon as response
headers arrive, then reads at most 32 KiB for each body item. Document stream
credit controls producer advancement; it does not control buffering inside the
OS or HTTP transport. Cancelling, navigating or ending enumeration disposes the
owned response. Generic HTTP exposes error status bodies as well as success bodies.
Native callers can use `await using var response = await client.SendStreamingAsync(...)`
and read `response.Body`; `SendAsync` and `UploadAsync` remain bounded buffered
conveniences. The single-reader response enforces the cumulative body limit,
including responses without a declared length. Its original operation deadline
continues through body reads and consumer pauses; expiry or client disposal
aborts the transport even when no read is pending. Consume to EOF or dispose
the response. Earlier chunks can precede a body limit or transport error, so
consumers must observe the stream's terminal result. Upload request buffering
and redirect replay behavior are unchanged.
`ProcessPlugin.run` caps total captured output at 256 KiB; `output` streams the
configured process service limit. File lengths, SQLite integers and insert row
IDs use decimal strings. SQLite writable endpoints are absent unless the host
constructs the plugin with `writable: true`; query SQL still cannot attach files.
The JSON store plugin takes a host-created `JsonStore<JsonElement>`; use your
source-generated context's `JsonElement` metadata. Logging/CLI/environment
endpoints expose only what the host explicitly supplies or grants.

`FileHandlePlugin` exposes open/read/write/seek/length/truncate/flush/close with
document-owned tokens. Open uses .NET `FileMode` and `FileAccess`; permissions
are checked before opening or truncating. Handle reads accept at most 64 KiB per
guest request. Seek offsets and lengths are signed decimal strings. The owning
scope's size limit bounds handle positions, reads, writes and resize operations.
`SharedStorePlugin` exposes open/get/set/delete/snapshot/keys/clear/reset/save/
status/close using host-declared aliases and document-owned tokens. Different
leases for one alias observe the same state. Autosave is opt-in with an interval;
save failure retains dirty memory, exposes `saveFailed`, and can be retried.
Final release and shutdown flush pending changes. Duplicate aliases for a file
are rejected; sharing across processes is outside this in-process contract.

`DesktopEnvironment` includes the OS version and current culture/UI culture;
these values are queried only when explicitly requested, never automatically
logged. `DesktopLogOutputs` composes selected callbacks or stdout/stderr, while
`RotatingFileLogOutput` provides one-owner-per-file app logging. The host chooses
the scoped path, maximum file bytes and retained rotation count. Oversized
existing logs fail explicitly. Newlines in messages are escaped to prevent
forged records. These are ordinary application log outputs, not validation
evidence collection, archives, automatic environment inventories or uploads.

The host can add subtree `ScopedFileSystem.Allow`/`Deny` rule leases; guests
cannot create rules or choose another root. Denials override baseline permissions
and grants. Disposing a rule removes it. Effective revocation closes affected
file leases and watches; every retained handle operation rechecks its captured
path/access and queued watch events are checked again before delivery. File
opens, watch admission, directory mutations and atomic replacement commits share
the policy gate, so a later admission cannot use a previously resolved path
after denial returns. Already admitted I/O can finish; cancellation cannot undo
a prior write. These policy checks do not add race-safe native open-beneath
semantics against another actor replacing directories.

`FileTransferPlugin` exposes `download`/`upload` streams with a captured host file
scope and HTTP client. Requests contain a relative path and URI, not file bytes.
Progress contains decimal-string `transferred`/`total` byte counts and a retry
`attempt`; a separate `complete` event confirms success. The callback/stream is
awaited for backpressure and the HTTP deadline includes body and progress waits.
Downloads stage under the destination directory and publish only after a complete
bounded successful response, flush and current write-policy check. Cancellation,
size errors, revoked write access and failed HTTP status preserve the previous
destination. Uploads reopen/revalidate a bounded source for redirect replays;
progress can restart for a new attempt. An upload is not an immutable snapshot
of a file another process changes, and cancelling it cannot retract bytes already
received by the server. Disposing the HTTP client cancels its operation tokens.

WebSocket guest leases are random tokens checked against native window,
webview, origin and document identity. Navigation revokes the connection even
when the guest never receives from it. `receive` has one consumer and disposes
the lease on cancellation or completion. Message data is split into 32 KiB
chunks; accumulate chunks until `endOfMessage` before interpreting text.
Close status is a nullable numeric WebSocket close code. Connect concurrency is
bounded; shutdown cancels and awaits outstanding connections. All redirects are
rejected before contacting a second URI.

Use `EndpointRegistry.AddStream` to bind a watch or process output to the current
document cancellation token. A handler captures its host-created service/scope;
the guest supplies only operation data. Dispose the watch/process lease in the
iterator's `finally` block. A stream's permission must be granted separately.
Process output is binary chunks tagged as stdout/stderr; it has one consumer.
`Completion` waits for output delivery, so consume output concurrently. A slow
consumer applies backpressure to the child. `RunAsync` closes stdin immediately;
`Start` supports explicit input and `CloseInput`. Nonzero child exit is a result,
while start/policy/I/O/cancellation failures are errors. Whitelisting an
interpreter or a general-purpose tool with permissive arguments can grant broad
code execution; the argument validator is part of the trusted host policy.

Filesystem checks reject symlinks/reparse points in existing path components and
reject lexical traversal, alternate data streams and absolute guest paths. They
do not provide race-free open-at/beneath semantics against an attacker replacing
directories during operations. Grant only directories whose structure is trusted.
The same restriction applies to SQLite database/journal paths. Watches are change
hints, not lossless journals. Their raw event shapes, duplicates and timing vary
by OS. Queue overflow or a watcher error terminates enumeration; rescan before
resuming. Consumer cancellation, early enumeration exit, scope disposal and guest
navigation release the native watcher. Maintained checks separate real OS change
events from deterministic callback-error/queue-overflow injection; they do not
claim to reproduce an OS notification-buffer overflow.
Atomic replacement flushes the new file before a
same-directory rename; directory-entry durability after power loss is OS-specific.
The JSON store serializes one instance, without cross-process transactions.
Recursive filesystem operations preflight a bounded trusted tree, reject links
and prohibit copying a directory into itself. A later I/O error or cancellation
can leave a partially copied/removed tree; these operations are not transactions.
`lstat` reports a leaf link without following it, with unavailable link length
and timestamps represented as null. Parent path components must remain trusted.
HTTP origin checks constrain URI authority, not DNS/IP routing or OS network access.
The default opener starts the OS launcher (Windows ShellExecute, Linux
`/usr/bin/xdg-open`, macOS `/usr/bin/open`). Submission does not establish that
the target application displayed content or accepted it. External applications
are not killed with the desktop session. Actual OS opening remains a separate
interactive validation path; synthetic tests use an explicit launcher callback.
Reveal requests selection on Windows/macOS; the Linux fallback opens the
containing directory, with `selectionRequested: false`. A receipt describes
what was submitted, not what a file manager actually displayed.

SQLite uses Windows' `winsqlite3` or the system `sqlite3` library on Linux/macOS.
It does not enable extension loading and denies SQL-controlled ATTACH, PRAGMA,
transaction/savepoint commands and migration-history edits. `QueryAsync` also
denies writes. Migration scripts execute within a host-owned transaction; version,
description and SHA-256 SQL history must match exactly. No legacy storage reader
or automatic migration is included. Native library availability and target-OS
execution must be verified separately.

Run focused functional checks using synthetic temporary data only:

```sh
dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release
dotnet publish tests/NetWiv.Desktop.Extensions.Tests -c Release -r win-x64 -p:PublishAot=true -o artifacts/extensions-aot
```

Execute the published program after publishing; a successful publish alone is
not NativeAOT runtime validation. Portable service checks do not validate native
window, clipboard, notification, dialog or global-shortcut behavior.
