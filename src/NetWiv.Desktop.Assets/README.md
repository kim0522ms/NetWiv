# Desktop assets

`AssetBundle` serves snapshots of trusted application build output.
Its local origin, CSP and size limits belong to the application. Single byte
ranges use slices of that snapshot. `HEAD` has no response body.

For managed `netwiv dev`, load `AssetBundle.FromDirectory(Path.Combine(AppContext.BaseDirectory, "wwwroot"))`
and assign `ResourceHandler = assets.HandleAsync`. The Blazor host also registers
its application bundle. The CLI and SDK together enable updates from the
configured local asset directory, including the generated scoped stylesheet.
A valid snapshot replaces the previous one atomically. Local stylesheet links
refresh in place on CSS-only edits. Other changes reload local documents.
Unchanged bytes, external documents, and unrelated resource handlers receive no
refresh. A custom handler wrapping the delegate needs its own update mechanism.
`FromFiles`, non-development runs, deployments and NativeAOT retain their original
snapshots. Browser requests never open source files.

`FileAssetRegistry` serves files selected by trusted host code, such as native
file-picker results. Compose one registry per WebView resource handler. Call
`Grant(path, documentLifetime)` with that document's cancellation token, then
give the guest the returned lease's opaque URL. Dispose the lease to revoke it;
navigation cancellation and registry disposal also revoke grants. Never expose
`Grant` as an endpoint accepting arbitrary guest paths.

Each grant opens a file handle immediately and follows that opened object if
its path changes. It does not freeze file contents or authorize a directory.
Concurrent writes remain visible. A truncated buffered read returns a conflict
response. A stream truncated after headers were sent aborts that transfer.
The default budgets are 64 open files, 64 concurrent requests, 1 MiB per range
and 16 MiB for a whole-file request. Large files require byte-range requests.
`HEAD` supplies `ResourceResponse.HeadRepresentationLength` without reading the
file into memory. Revoked URLs cannot authorize a later document.

Use `HandleStreamAsync` for on-demand delivery and set `maximumWholeFileBytes`
to the largest permitted whole-file response. This preserves the same range,
document, origin and concurrency checks as `HandleAsync`. The simultaneous request
budget includes streams until the backend closes them. With custom transports,
dispose the returned `BodyStream` even if the caller abandons the request.

For other resources, return `ResourceResponse.FromStream(200, contentType, source, length)`
with a readable stream at its starting position and an exact nonnegative length.
The backend owns that stream, reads up to 64 KiB at a time and disposes it on
completion or cancellation. Implement cancellation-aware `ReadAsync` without a
dependency on the UI thread. Return a new stream for each request. HEAD reports
the representation length and never reads the source.

File responses carry `Cache-Control: no-store`, `nosniff` and a sandbox CSP with
no script or same-origin permission. A selected HTML or SVG file must not become
privileged application code. These grants support untrusted file data and media;
trusted application pages belong in `AssetBundle`.
