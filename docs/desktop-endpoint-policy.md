# Trusted endpoint argument policy

The independent desktop runtime can require a .NET policy before an admitted
document invokes application code. Register it with
`builder.Permissions.RequireRequestPolicy`. It applies to unary calls, JSON and
binary response streams, and upload admission. It runs in the host rather than
in document JavaScript, so replacing the frontend client or calling its native
bridge directly cannot replace or bypass the policy.

```csharp
builder.Permissions.AllowLocal("settings.setTheme");
builder.Permissions.RequireRequestPolicy((request, cancellation) =>
{
    cancellation.ThrowIfCancellationRequested();
    // Grant registration and native origin verification have already succeeded.
    if (request.Endpoint == "settings.setTheme"
        && request.Arguments.ValueKind == JsonValueKind.String
        && request.Arguments.GetString() is "dark" or "light")
        return ValueTask.FromResult<JsonElement?>(request.Arguments);
    return ValueTask.FromResult<JsonElement?>(null);
});
```

The policy receives the registered endpoint ID, a JSON snapshot, and the
host-created `EndpointContext` containing window, webview, origin and document
identity. Return a JSON value to approve or replace the arguments; return null
to deny. Async policies may consult trusted application state. Each decision
applies to one request and never creates an endpoint or origin grant. The policy
is registered once before application build; permission registration then freezes.

Native frame/source verification, document capability verification and explicit
endpoint permission checks precede the policy. A missing grant or explicit deny
cannot be overridden by its result. Argument deserialization and the endpoint
handler run only after approval. Response producers cannot open before approval;
uploads receive no body credit before approval. The policy filters upload metadata,
not the subsequent body bytes: an approved upload handler must validate its own
content while consuming the bounded stream.

Input and output have independent JSON lifetimes. Approved output is serialized
with a bounded writer using the endpoint's request limit (1 MiB by default)
and the ordinary JSON depth limit. The same check applies to standalone
`EndpointDispatcher` calls and session calls. Invalid,
undefined, disposed or oversized policy output and policy exceptions deny the
request with a generic `permission_denied` response. Private exception details are
not sent to the document. Cancellation and navigation revoke pending decisions;
an eventual approval cannot revive their endpoint execution. Async approval keeps
the unary endpoint's initial execution on the UI dispatcher.

The policy itself is trusted host code. It must observe cancellation and avoid
performing endpoint side effects during argument review. Cancellation cannot roll
back work that trusted application code already performed. This facility does not
prevent a compromised document from making requests that the policy explicitly
approves or from reading information an endpoint deliberately returns.

## Replacing the adopted isolation hook

The old `IsolationPattern` placed a JavaScript payload hook in a sandboxed opaque
iframe and used authenticated encrypted payloads so the native receiver could
require passage through that hook. The independent runtime moves the decision
into .NET before endpoint dispatch. It needs no iframe-held key, encrypted IPC
envelope, isolation scheme, guest hook or legacy runtime fallback. The security
property is enforcement of trusted argument policy outside document control.

Move each old hook's validation and rewriting into `EndpointRequestPolicy`, using
the native `EndpointContext` rather than guest-supplied origin or window fields.
Register explicit endpoint grants separately. Browser-only hook code must be
rewritten using ordinary .NET APIs; the old configuration and JavaScript hook are
not loaded. No policy is installed implicitly. Without a configured policy, the
runtime retains its explicit endpoint grants and document authority checks but
does not claim this additional argument-filtering boundary.

`EndpointPolicyTests` exercises rejection, rewriting, grant/provenance bypass,
navigation/cancellation, response-stream and upload admission, JSON ownership and
bounds, and exception redaction. Managed tests establish host policy behavior.
The `SEC-ISOLATION` inventory's native and NativeAOT acceptance remains subject to
executing the corresponding browser scenario on each target platform; a source
file, this document or a managed fake is not native execution evidence.
