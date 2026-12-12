# Desktop assets

`AssetBundle` serves an immutable snapshot of trusted application build output.
Its local origin, CSP and size limits belong to the application. Single byte
ranges use slices of that snapshot; `HEAD` has no response body.

`FileAssetRegistry` serves files selected by trusted host code, such as native
file-picker results. Compose one registry per WebView resource handler. Call
`Grant(path, documentLifetime)` with that document's cancellation token, then
give the guest the returned lease's opaque URL. Dispose the lease to revoke it;
navigation cancellation and registry disposal also revoke grants. Never expose
`Grant` as an endpoint accepting arbitrary guest paths.

Each grant opens a file handle immediately and follows that opened object if
its path changes. It does not freeze file contents or authorize a directory.
Concurrent writes remain visible; a truncated read returns a conflict response.
The default budgets are 64 open files, 64 concurrent requests, 1 MiB per range
and 16 MiB for a whole-file request. Large files require byte-range requests.
`HEAD` supplies `ResourceResponse.HeadRepresentationLength` without reading the
file into memory. Revoked URLs cannot authorize a later document.

File responses carry `Cache-Control: no-store`, `nosniff` and a sandbox CSP with
no script or same-origin permission. A selected HTML or SVG file must not become
privileged application code. These grants support untrusted file data and media;
trusted application pages belong in `AssetBundle`.
