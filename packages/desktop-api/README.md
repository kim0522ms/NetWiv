# @netwiv/desktop

Independent TypeScript client for the NetWiv .NET desktop toolchain. The package
contains its complete runtime and has no runtime npm dependencies.

```ts
import { connectDesktopClient, defineEndpoint } from '@netwiv/desktop';

// Normally emitted from the application's .NET endpoint contract.
const greet = defineEndpoint<{ name: string }, { greeting: string }>('app.greet');
const desktop = await connectDesktopClient();
const result = await desktop.invoke(greet, { name: 'World' });
console.log(result.greeting);
desktop.dispose();
```

Native document activation is asynchronous. `connectDesktopClient()` waits for
its readiness event, rechecks the installed bridge and defaults to a 10-second
timeout. Pass `{ timeoutMs, signal, maxInFlight }` to control that wait and local
admission. A readiness event alone cannot establish a connection. For an already
installed bridge or host tests, `createDesktopClient(bridge?)` creates a client
immediately; it captures the bridge available at that moment.

Importing the package outside a desktop document is supported. Invoking through
an unavailable bridge rejects with `DesktopError` code `unavailable`.
The native host installs `__NETWIV_DESKTOP__` for a committed main-frame document.
The client validates protocol 1.0 and binds requests and results to that document
epoch. Native ingress authenticates the sender, capability and current document
and evaluates explicit endpoint permissions. Creating an endpoint or supplying
a custom bridge grants no native authority.

Each client admits at most 256 requests; `maxInFlight` can lower that limit via
`createDesktopClient(undefined, { maxInFlight: 16 })`. Request IDs are strings
with a random client prefix. The default UTF-8 envelope budget is 1 MiB.
The native bridge advertises the effective budget for each allowed endpoint
through `envelopeLimit(id)`, accounting for the capability it adds. Configure
larger JSON calls with `EndpointRegistry.SetJsonLimits` in the host. The host
also checks the argument and response sizes. Treat `message_too_large` as a
failure of that call. Other operations on the bridge remain available.
Arguments must contain JSON values within the wire's 64-level nesting limit,
including envelope metadata. Encode
64-bit integers as decimal strings; unsafe integer numbers, bigint, undefined,
cycles and custom class instances are rejected.

Pass `{ signal }` to `invoke` to request cooperative cancellation. A signal
already aborted at admission prevents sending the request. After admission,
the client waits for the host's terminal result: cancellation does not imply
that a completed mutation was undone. `dispose()` unsubscribes, requests
cancellation and rejects outstanding calls with `disposed`. Native document
closure rejects them with `document_closed`; a client cannot be reused after
closure. Native errors preserve their `code` and `message` in `DesktopError`.

`defineStreamEndpoint<TArgs, TItem>(id)` binds a JSON stream contract. Call
`desktop.stream(endpoint, args, { bufferSize: 8, signal })` and consume its
`AsyncIterableIterator<TItem>`. Each stream permits one pending reader and at
most 32 outstanding items. The host also limits all active streams in one
WebView to 32 outstanding items together. Each serialized JSON item is at most
256 KiB. Producers advance only with available credit; each consumed item
acknowledges its exact decimal-string sequence. Gaps, duplicates, invalid EOF
and excess items terminate the subscription. `return()`, an aborted signal,
document closure and disposal cancel the producer and release admission.
Cancellation of a stream stops consumption; it cannot forcibly stop application
code that ignores cancellation. Producer code runs outside the UI thread.

`defineBinaryEndpoint<TArgs>(id)` with `desktop.binary(endpoint, args, options)`
returns bounded `Uint8Array` chunks. The host transfers ownership of a .NET
`Stream` and disposes it at completion, error or cancellation. The current
transport uses explicit canonical base64 chunks of at most 48 KiB decoded,
using the same credit and document authority rules. It has no global payload
map, JSON byte arrays or zero-copy claim. Engines with `Uint8Array.fromBase64`
decode directly; older engines use a bounded indexed fallback.

`defineUploadEndpoint<TArgs, TResult>(id)` with
`desktop.upload(endpoint, args, byteSource, { signal })` sends an iterable or
async iterable of `Uint8Array` chunks and returns the endpoint's typed result.
The client does not open or pull the byte source before native admission. Large
source items are split into 48 KiB frames without copying the entire source;
the next frame waits until the native consumer has read the previous frame in
full. An empty source sends EOF at sequence zero. Individual empty chunks and
non-byte values are rejected.

Register the .NET receiver with `EndpointRegistry.AddUpload<TArgs, TResult>`
and source-generated JSON metadata. Its handler receives a nonseekable `Stream`
and consumes it asynchronously, for example with `CopyToAsync`. Length and
synchronous reads are unsupported; position reflects bytes consumed. Native
admission reserves at most 32 uploads per WebView, each with one 48 KiB inbound
chunk. This inbound capacity is separate from outgoing stream credit. A host
policy runs before upload readiness. Wrong sequences, duplicate chunks, invalid
base64 and premature EOF terminate the request. Cancellation and navigation
revoke its input buffer and admission slot even when application code ignores
cancellation. Early handler completion disposes the native body, closes the
guest source iterator and discards late data/credit.

A single call can upload bytes and stream the response at the same time.
Use `defineUploadStreamEndpoint<TArgs, TItem>` with `desktop.uploadStream` for
typed items, or `defineUploadBinaryEndpoint<TArgs>` with `desktop.uploadBinary`
for bytes. Both return async iterators.

```ts
const transform = defineUploadBinaryEndpoint<{ format: string }>('transform')
for await (const bytes of desktop.uploadBinary(transform, { format: 'raw' }, source, { signal })) {
  await output.write(bytes)
}
```

Register `AddUploadStream<TArgs, TItem>` or `AddUploadBinary<TArgs>` on the
host. The first response can arrive before the last input chunk. Each direction
waits for its own credit. Breaking out of the loop or aborting the signal
cancels both directions. If the host ends the response early, the client
closes the source iterator. A buffered `[Body]` handler receives the entire
bounded input before it starts.

Opening a stream sends its admission request immediately. Applications that
must prove server-side setup before another action should make the producer's
first item a ready message and await that item. A retained completed iterator's
buffered output belongs to its caller. Native transport limits exclude browser
engine copies, serializer scratch storage and arbitrary state retained by
application handlers.

Maintainer checks: `npm ci --prefix packages/desktop-api`, then
`node tests/desktop-api/run.mjs` from the repository root.
After building `tests/NetWiv.Desktop.Tests` and
`tests/NetWiv.Desktop.Protocol.Tests` in Release, run
`node --test tests/desktop-api/bootstrap.test.mjs` to check the actual production
bootstrap against the SDK, including immutable engine-origin and nonce activation, capability stamping,
message size and document closure. These are synthetic protocol checks.

Portable extension clients wrap the endpoints registered by the corresponding
`NetWiv.Desktop.Extensions` plugins. Every factory takes an explicit ID matching
host registration; there is no implicit plugin ID, discovery or permission grant:

```ts
import { createDesktopClient, createFileSystemClient, createHttpClient } from '@netwiv/desktop';
const client = createDesktopClient();
const files = createFileSystemClient(client, 'workspace'); // new FileSystemPlugin("workspace", hostScope)
await files.writeText('message.txt', 'Hello'); // UTF-8 within the granted write scope
const message = await files.readText('message.txt', { encoding: 'utf-8' });
for await (const bytes of files.read('relative.bin')) { /* Uint8Array; break cancels the stream */ }
const http = createHttpClient(client, 'network'); // new HttpPlugin("network", hostHttpClient)
for await (const event of http.send({ method: 'GET', destination: 'https://allowed.invalid/' })) {
  if (event.kind === 'headers') console.log(event.status);
  else { /* event.data is a Uint8Array chunk; terminal failure can follow earlier chunks */ }
}
```

Factories cover filesystem/raw watch, file handles, HTTP, process aliases, JSON
stores, shared store aliases, SQLite, WebSockets, scoped file transfers,
environment/CLI/logging and opener submission. JSON byte fields are converted to
and from `Uint8Array`; file reads use the binary protocol. HTTP, process output,
WebSockets, watches and transfer progress use the existing credit/cancellation
stream protocol. Int64 lengths, offsets and SQL integers remain decimal strings;
`extensionInt64` also accepts `bigint`, never a potentially rounded number.
Native enum constants are numeric wire values. File/shared-store/socket resources
provide `close()` and `dispose()` with one shared completion; use `try/finally`.
Returning from a socket receiver closes its token, so grant both receive and close.
Receive denial or cancellation also attempts close: it does not assume the native
iterator was admitted. Await `close()` to observe any cleanup rejection. Only a
successful native receiver completion confirms that its token was already released.
Socket byte chunks retain `endOfMessage`; text chunks need a streaming UTF-8 decoder.

Host availability and grants still decide whether a method can execute. SQLite
execute/transaction endpoints exist only for a writable plugin. Opener file/reveal
exist only when a file scope was supplied; their receipts acknowledge submission,
not display. Watch events retain OS-specific shapes and duplicates; overflow is
an error requiring a rescan. File-transfer `upload` reads an existing host-scoped
file and streams progress; it is not a guest `DesktopClient.upload` registration.
Guest byte upload requires an application-defined upload endpoint.
Persisted grants, window-state/positioner, local asset servers, vault
and OS integration currently have no portable guest endpoints and are not
invented by these factories. These wrappers do not extend native functionality
or claim additional platform/GUI acceptance.

### Wayland cursor confinement

The .NET host must opt the window into `EnableCursorConfinement` and grant
`desktop.window.cursorConfinement`. A grant for `desktop.window.cursorGrab`
does not authorize this stream. Check the window's interaction capabilities
using the separate `desktop.window.interactionCapabilities` grant.

```ts
import { createDesktopApi, WindowInteractionCapability } from '@netwiv/desktop';

const windowApi = createDesktopApi(desktop).window();
const control = new AbortController();
if ((await windowApi.interactionCapabilities()) & WindowInteractionCapability.CursorConfinementRequest) {
  for await (const state of windowApi.requestCursorConfinement({ signal: control.signal })) {
    console.log(state);
  }
}
```

The stream reports `Pending`, optionally `Active`, then `Released` on native
release. A compositor may leave the request pending. Abort from another event
handler with `control.abort()`, or exit the loop to release early. Local
cancellation ends the subscription without waiting for a final item.
Only opted-in windows deny WebKit pointer lock.

### Native file selections

Call `const files = await api.dialog.selectFiles({ kind: 'OpenFiles' })` and
`await api.getFilePath(files[0])` after checking the array is nonempty. This
uses the existing `desktop.dialog.file` grant. Linux and macOS return native
selection handles tied to the same client. Copies, objects from other clients
and arbitrary browser files do not identify a native selection. Cancellation
returns an empty array. File reads and writes require separate grants.
