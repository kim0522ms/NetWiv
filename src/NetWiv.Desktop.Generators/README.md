# NetWiv Desktop generation

Reference `NetWiv.Desktop.Generators` as an analyzer alongside `NetWiv.Desktop`.
The independent generator has no legacy framework, Rust or upstream frontend
dependency. It emits static dispatch, explicit JSON codecs and one matching
TypeScript/schema contract. It never writes files, loads application assemblies
or accesses the network.

```csharp
using NetWiv.Desktop;

internal sealed record GreetingRequest(string Name, long Revision);
internal sealed record Greeting(string Message, long Revision);

internal static class Commands
{
    [DesktopEndpoint("greet")]
    internal static ValueTask<Greeting> Greet(GreetingRequest request,
        EndpointContext context, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new Greeting($"Hello {request.Name}", request.Revision));
    }
}

// After creating a DesktopApplicationBuilder:
// NetWiv.Desktop.Generated.DesktopEndpoints.Register(builder.Endpoints);
// builder.Permissions.AllowLocal("greet");
```

Use public or internal non-generic methods in accessible non-generic types.
`EndpointContext` and
`CancellationToken` are optional injected parameters. The supported return forms
are a JSON value, `Task<T>`, `ValueTask<T>`, `IAsyncEnumerable<T>`, `Stream`,
`Task<Stream>` and `ValueTask<Stream>`. Stream ownership transfers to the runtime.
Handlers returning `void`, `Task` or `ValueTask` reply with JSON `null`.
The generator rejects `async void`. Registration grants no permissions.

### Named arguments, scoped handlers and modules

Zero JSON parameters take `{}`. A single parameter takes its value directly
unless the attribute sets `NamedArguments = true`. Multiple parameters take
one object keyed by exact C# parameter names. All keys are required, including
nullable arguments. Missing, duplicate and unknown keys fail before dispatch.

```csharp
// In a referenced library with Microsoft.Extensions.DependencyInjection.Abstractions
public sealed class Totals
{
    [DesktopEndpoint("totals.add")]
    public int Add(int left, int right, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return checked(left + right);
    }
}
```

```csharp
// In the application
using Microsoft.Extensions.DependencyInjection;
using NetWiv.Desktop;
using NetWiv.Desktop.Generated;

[assembly: ImportDesktopEndpoints(typeof(Totals))]

// Keep the provider alive until the desktop session stops.
using var services = new ServiceCollection().AddScoped<Totals>().BuildServiceProvider();
DesktopEndpoints.Register(builder.Endpoints, services.GetRequiredService<IServiceScopeFactory>());
builder.Permissions.AllowLocal("totals.add");
```

Call `await createCommands(client)['totals.add']({ left: 2, right: 3 })`.
Register instance handlers and their dependencies in the application's DI
container. A parameter marked `[FromServices]` is also resolved from the same
per-call scope and omitted from the wire contract. The generated handler
awaits disposal on completion, exception and cancellation. Return materialized
JSON values that remain valid after disposal. For a binary or item stream,
the response consumer keeps the scope alive until the stream or iterator has
been disposed, including failure and cancellation. Instance methods and
static methods with injected services use the same lifetime. Static-only
applications without injected services keep the one-argument registration
and need no DI package.

Import each referenced assembly explicitly with a marker type. The generator
collects its public endpoints and assembly-level events at compile time.
Use public wire types and JSON contexts for imported contracts. Imports do
not propagate transitively. Duplicate IDs or event names fail the build.
The Desktop SDK exports the combined `endpoints.ts` and `endpoints.schema.json`
from the host's generated sources.

### Managed callers

Register a dedicated backend grant before building, then issue the handle from
trusted host code. Select capability names from configuration you control.

```csharp
builder.Permissions.AllowBackend("automation", "greet");
// Inside the startup callback with a running DesktopSession:
var relay = session.CreateInvokeAuthorization("automation");
using var input = JsonDocument.Parse("""{"name":"World","revision":"1"}""");
var reply = await session.InvokeAsync(relay, "greet", input.RootElement);
```

Handles belong to one session or standalone dispatcher. Empty selection grants nothing. `DenyBackend`
always wins, including rules outside the selection. Handlers must interpret
`context.BackendScope` (selected allow values plus every `DenyBackendScope`
value). The host request policy runs after admission. `context.IsBackend` is
true, the origin is `netwiv://backend` and all document identifiers are empty.
Caller cancellation and session shutdown apply independently of navigation.
Handler exceptions propagate to the caller. Registered code runs in the host
process with its privileges.

A headless HTTP or WebSocket host can use the generated registration directly.
Build one dispatcher at host startup and select grants from authenticated host
state. Constructing the dispatcher freezes registrations and permissions.

```csharp
var endpoints = new EndpointRegistry();
DesktopEndpoints.Register(endpoints, scopeFactory); // Omit the factory for static-only commands.
endpoints.SetJsonLimits("echo", requestBytes: 2 * 1024 * 1024, responseBytes: 2 * 1024 * 1024);
var permissions = new EndpointPermissions();
permissions.AllowBackend("relay", "echo");
using var dispatcher = new EndpointDispatcher(endpoints, permissions);
var grant = dispatcher.CreateInvokeAuthorization("relay");
using var args = JsonDocument.Parse("""{"text":"sample","size":6}""");
var result = await dispatcher.InvokeAsync(grant, "echo", args.RootElement);
```

Both `DesktopSession` and `EndpointDispatcher` expose the following operations.

| Method | Input after grant, ID and JSON arguments | Result |
| --- | --- | --- |
| `InvokeAsync` | Optional cancellation token | Owned JSON element |
| `InvokeUploadAsync` | Caller-owned readable stream, optional cancellation | Owned JSON element |
| `InvokeUploadItemsAsync` | Caller-owned readable stream, item callback, optional cancellation | Items delivered in order |
| `InvokeUploadBinaryAsync` | Distinct caller-owned source and destination streams, optional cancellation | Bytes copied to destination |
| `InvokeBinaryAsync` | Caller-owned writable stream, optional cancellation | Copies until EOF and disposes the producer |
| `InvokeItemsAsync` | Async callback for each JSON element, optional cancellation | Awaits each callback before advancing |

For HTTP, pass the request body or response stream and the disconnect token.
For WebSockets, await each send in the item callback. Keep authentication,
transport frame limits and timeouts in the adapter. Never take a capability
name from a client. Use separate grants for unrelated resource owners.
Disposing the dispatcher requests cancellation. Await outstanding calls before
disposing the service provider.

Set limits on the owning registry after registration and before building.
Each JSON limit accepts 1 byte to 64 MiB. The backend counts serialized UTF-8
arguments (1 MiB default). Document calls keep the default 1 MiB envelope,
including authority fields. Larger argument budgets allow an extra 1024 bytes
for framing. The JSON result limit defaults to 1 MiB minus 1024 bytes, including
upload results. JSON escaping and field names count. A request policy's returned
arguments must also fit, or authorization fails. Buffered bodies retain their
1 MiB ceiling and item streams retain the 256 KiB per-item limit. Use streams
for larger bodies and binary results. The host must enforce total transfer quotas.

Catch `PayloadTooLargeException` and inspect `Kind` and `LimitBytes`. HTTP adapters
can return 413 for `EndpointPayloadKind.Request`. An oversized response is a
separate server-side failure. Documents receive `message_too_large`.

Guest bindings, plugin registrations and endpoints added through
`builder.Endpoints.ForDocumentsOnly()` cannot receive backend calls.
Document permissions and backend grants are independent.

`context.BackendResources.Add(value)` takes ownership of an `IDisposable` and
returns a GUID. Expose `Close(id)` only through an authorized handler. Only
the same handle can close a retained resource. Failed calls dispose their new
resources and session or dispatcher teardown disposes remaining resources. The resource
interface on a saved context expires when the call returns.

### Injectable frontend commands

The generated `endpoints.ts` exports the descriptors and a frozen command
collection factory. Its SDK import is type-only. A preview can supply just the
client methods used by its contract. For a JSON-only contract:

```ts
import { createCommands } from './endpoints.js';

const preview = createCommands({
  async invoke<TArgs, TResult>(endpoint: { id: string }, args: TArgs) {
    if (endpoint.id !== 'greet') throw new Error(endpoint.id);
    return { message: 'Hello', revision: '1' } as TResult;
  }
});
await preview.greet({ name: 'World', revision: '1' });
```

Pass a real `DesktopClient` for desktop use. Each wrapper forwards the typed
descriptor, arguments, optional upload source and options to the corresponding
client method. Mock results are the caller's responsibility. The factory grants
no endpoint permissions.

### Endpoint shapes

For a buffered request, use one `[Body] ReadOnlyMemory<byte> bytes` parameter
and optional JSON arguments. The generated command accepts the JSON
argument (use `{}` when absent), a `Uint8Array` or `ArrayBuffer`, and optional
invoke options including `signal`. The host rejects bodies over 1 MiB before
calling the handler. Use a `Stream` instead for larger bodies.

Declare `[assembly: EventPayload("progress", typeof(Progress))]` to export
`EventPayloads['progress']` and the event schema, even without any commands.
Pass `DesktopEndpoints.EventMetadata<Progress>("progress")` to
`DesktopGuestBindings.EmitAsync` to use the generated wire format. The optional
`JsonContext` property selects the same static policies as an endpoint.
An event declaration grants no permissions and does not validate incoming
guest events at runtime.

An additional `Stream` parameter supplies a borrowed binary request body alongside
the typed JSON request. Documents supply a nonseekable read-only stream. Backend
callers retain ownership of their source and destination. Read asynchronously with
the injected cancellation token and do not retain or dispose the input.

| Method result | Frontend descriptor | Client method |
| --- | --- | --- |
| JSON value, `Task<T>` or `ValueTask<T>` | `defineUploadEndpoint` | `upload` |
| `IAsyncEnumerable<TItem>` | `defineUploadStreamEndpoint` | `uploadStream` |
| `Stream`, `Task<Stream>` or `ValueTask<Stream>` | `defineUploadBinaryEndpoint` | `uploadBinary` |

An item or byte response can start before the upload finishes. The handler's
scope and input remain available until response completion or cancellation.
A returned stream belongs to the dispatcher unless it is the borrowed input
itself. The schema describes the binary request body separately. For a small
buffered request use `[Body] ReadOnlyMemory<byte>` with the same response types.

DTOs may use accessible concrete classes/records or structs, closed generic DTOs,
inherited public properties, and an accessible constructor matching members.
An accessible `[JsonConstructor]` takes precedence over inferred constructors.
Remaining public setters/init accessors accept only present input members, so
absent optional input preserves initializer and constructor state. Constructor
parameters use their declared optional defaults; otherwise a nonnullable
constructor-bound member is required. C# `required` and `[JsonRequired]` also
require input presence. Nullable means an explicit JSON null is accepted.
Output-only getters and input-only setters have separate directional contracts.
Public fields opt in through `[JsonInclude]` or the selected context's
`IncludeFields`; readonly fields can be output-only or constructor-bound input.
Overrides select the most derived declaration; ambiguous hidden members are diagnosed.

Optional init accessors on non-generic types use .NET 8 `UnsafeAccessor`.
For generic setters, a top-level source `partial` class can use an internal
tagged constructor that preserves the original constructor and constraints.
Other shapes, including nested types and inherited generic properties, use
object initializers for each presence combination of up to four unbound
optional init setters. Larger sets and init extension data bind a typed
delegate for each known public setter. The generated code supplies a constant
declaring type and method name for trimming and NativeAOT. The number of
delegates grows linearly and missing properties keep their initial values.

This construction path also supports non-generic record classes and explicit or
implicit default constructors. The selected original constructor and its base
constructor run exactly once for each accepted request. Malformed values are
rejected before construction. Absent init members retain the original constructor
and initializer values; explicitly present nulls still follow the declared nullable
contract. Actual framework JSON 8 source metadata can overwrite absent init members
with default values. The independent codec intentionally preserves its documented
defaults instead; tests compare fully present reads to actual metadata, serialize
the explicitly constructed expected values through that metadata, and verify the
separate absent-value behavior. Named preset metadata retains its own STJ semantics.

Without a selected context, member names lowercase their first character.
`[JsonPropertyName]` overrides naming. An endpoint may explicitly select static
options with `[DesktopEndpoint("id", JsonContext = typeof(MyJsonContext))]`.
The accessible nongeneric `JsonSerializerContext` must declare
`[JsonSourceGenerationOptions(...)]`. Supported options are `IncludeFields`,
`DefaultIgnoreCondition = Never/WhenWritingNull/WhenWritingDefault`, and built-in
None/CamelCase/SnakeCaseLower/SnakeCaseUpper/KebabCaseLower/KebabCaseUpper naming.
Explicit `NumberHandling` flags 0 through 7 and `UseStringEnumConverter`
also select the numeric/enum rules below.
For ordinary contexts the generator reads these declared options and emits its
independent codecs. It does not infer an arbitrary context from the assembly.
The same DTO under different selected contexts gets separate codecs,
TypeScript declarations and schema definitions. `WriteIndented` and
`GenerationMode` ordinarily do not change the independent codec shape; readonly
policies below explicitly restrict serializer generation modes. Explicitly
case-insensitive input outside a named preset remains diagnosed. Independent
exact member matching, duplicate rejection and requiredness rules above apply.

Named `JsonSerializerDefaults.General` and `Web` presets, and `Strict` when
declared by the referenced JSON version, select the **actual source-generated
context metadata** instead. Require explicit `GenerationMode = Metadata` and a
`[JsonSerializable(typeof(ExactRoot))]` declaration for each endpoint request,
JSON result and stream item. Per-type generation-mode overrides may be absent
or Metadata; Default, Serialization and combined overrides are diagnosed. The
generated registration caches each root's typed metadata directly through the
selected context's generated `IJsonTypeInfoResolver`. There is no reflection
resolver, runtime serializer discovery or fallback to an inferred context.
The context must be generated by System.Text.Json; runtime context/options
mutation and custom converters remain outside the automatically inferred contract.

General uses CLR member spelling, native JSON numbers and numeric enums. Web
adds camelCase, ordinal case-insensitive member reads and numeric strings on
input. Both permit missing non-required constructor arguments, explicit null
reference values, unknown input members and repeated members (last value wins).
Their reference declarations therefore include null and non-required constructor
inputs are optional. Explicit C# required / JsonRequired presence still applies;
a constructor marked SetsRequiredMembers disables the C# required-member check.
Strict additionally rejects unknown/repeated input members, respects annotated
member nullability, and requires every non-optional constructor argument,
including nullable parameters. Root and collection-element reference nulls are
still permitted by STJ; oblivious member annotations and unconstrained generic
members also permit null. Generic non-null constraints retain their metadata
null checks. Named
presets do not select the independent decimal-string or exact named-enum defaults:
native `long` / `ulong` / `decimal` JSON numbers are TypeScript `number`, exposing
JavaScript precision limits. Byte arrays use base64 strings in this mode.

Without a named preset, explicit `UnmappedMemberHandling.Skip` opens the input
object and ignores unknown members. `Disallow` retains rejection. Neither option
changes the output shape or permits duplicate keys in the independent codec.

Explicit preset options override the corresponding defaults: naming, number
handling, string enums, PropertyNameCaseInsensitive, UnmappedMemberHandling,
and (when provided by the target version) RespectNullableAnnotations,
RespectRequiredConstructorParameters and AllowDuplicateProperties. Other
unsupported options still produce a diagnostic. Preset extension-data members
are diagnosed because the serializer can write duplicate declared names from a
bag, making typed properties unsound after JavaScript collapses duplicate keys.
Use independent codecs for their collision checks, or manually register static
metadata with an explicit frontend descriptor. Member nullability override
attributes (AllowNull/DisallowNull/MaybeNull/NotNull), including getter returns,
setter value parameters and constructor parameters, also require that manual path.

Preset schemas annotate serializer selection, duplicate handling and unknown
member handling using `x-netwiv-serializerPreset`,
`x-netwiv-duplicateProperties` and `x-netwiv-unmappedMembers`. Case-insensitive
input has an open index signature, optional canonical properties and the schema
annotations `x-netwiv-propertyNameComparison: "ordinal-ignore-case"` and
`x-netwiv-requiredCanonicalNames`. A supplied case variation can satisfy a
required canonical name. Ordinary JSON Schema/TypeScript cannot fully validate
that comparison, duplicate-key behavior or numeric lexical/range constraints;
these declarations are not a validation-equivalence claim. Output retains the
canonical property spelling and its typed shape.

Context `DefaultIgnoreCondition = WhenWriting/WhenReading` is supported only
when the referenced framework declares the enum member, with the same explicit
Metadata/per-type mode restriction. Actual JSON 10 metadata treats these global
defaults as **inert**, preserving both directions and writing null/default
values. The generator follows that behavior; it does not silently apply the
different semantics of a member JsonIgnore attribute. Member conditions continue
to override the default. Use member attributes for directional omission. Numeric
casts do not enable unavailable conditions on .NET 8.

Contexts may explicitly set `IgnoreReadOnlyProperties` and `IgnoreReadOnlyFields`
with **`GenerationMode = JsonSourceGenerationMode.Metadata`**. Enabled flags
without this exact metadata-only mode produce an actionable diagnostic; generated
STJ serialization fast paths can select different members. Per-type
`[JsonSerializable]` may omit a generation-mode override or explicitly use
Metadata. Explicit Default, Serialization or combined modes are diagnosed at the
context: current .NET 8/10 source generators can emit a divergent fast path even
for an explicit per-type Default under a Metadata context.
Explicit `false` flags
do not impose the metadata-only restriction. These options affect output, not
constructor-bound input. A public getter without a public setter is read-only;
public init accessors remain writable. Scalar read-only properties/fields are
excluded according to their respective flag. Collection/dictionary members stay
serializable, including included read-only collection fields. Strings and byte
arrays count as scalar converters for this policy. An explicit member
`[JsonIgnore(Condition=...)]` overrides the read-only flag, then its own condition
applies. Suppressed getters are not evaluated. Output TypeScript/schema omit the
same members while input contracts retain constructor binding and ignored slots.

Use public fields with `IncludeFields = true` for this policy. A readonly scalar
`[JsonInclude]` field under `IgnoreReadOnlyFields` without an explicit member
ignore condition is diagnosed: STJ source-generated metadata installs a throwing
setter for that shape and does not apply the field policy normally. The diagnostic
suggests `IncludeFields = true` without `JsonInclude`, or an explicit member
condition. This narrow metadata-mode contract follows verified .NET 8/10 behavior;
it does not reproduce inconsistent fast-path results or claim general serializer
parity.

Member `[JsonIgnore]` supports Always/Never, conditional writing null/default,
and WhenWriting/WhenReading **when the consumer's referenced framework declares
those enum members**. A numeric cast cannot enable unavailable conditions on
.NET 8. Explicit `WhenWritingNull` on a nonnullable value member is diagnosed.
Conditional output properties are optional in TypeScript/schema. Input and
output have separate `Dto...Input` / `Dto...Output` declarations. A known
ignored-read/getter-only input slot accepts an arbitrary JSON value and is
represented as optional `unknown`; its unused CLR type needs no fabricated
codec. Unknown and duplicate properties are rejected unless extension data is
enabled. These are explicit independent codec rules, including preservation of
absent init defaults; they do not reproduce version-specific serializer bugs.

`[JsonExtensionData]` supports one non-required, non-constructor-bound
`Dictionary<string, JsonElement>` or `IDictionary<string, JsonElement>` member.
Its entries flatten into the object, represented by an `unknown` index signature
and `additionalProperties: {}`. Input clones JSON subtrees before the input
document is disposed, and populates an initialized bag (including an included
readonly field), or initializes a writable null bag. Getter-only properties
are output-only. Existing-key, known-member and tagged-discriminator collisions,
duplicate input keys and undefined `JsonElement` output fail. The enclosing
transport's byte/depth bounds still apply to arbitrary JSON subtrees. This does
not map arbitrary CLR `object` or converters to `any`.

An `object` parameter receives a cloned `JsonElement`. Its TypeScript type is
`unknown` and its schema accepts arbitrary JSON. Return JSON elements,
documents, nodes, primitive values, string-keyed object dictionaries or object
sequences. Arbitrary CLR instances require an explicit wire contract.

Declare a custom wire shape on the domain type. The independent codec calls the
two static methods directly and generates TypeScript and schema from the first
attribute argument. For example, the following code exposes a string.

```csharp
[DesktopWireConverter(typeof(string), typeof(CodeConverter))]
public readonly record struct Code(string Text);
public static class CodeConverter
{
    public static Code FromWire(string value) => new(value);
    public static string ToWire(Code value) => value.Text;
}
```

Unmapped polymorphism, undeclared custom serialization and unsupported
dictionary keys produce diagnostics.

Supported values are strings, booleans, finite numeric primitives, nullable
values, named enums, one-dimensional arrays, `List<T>`, `IList<T>`,
`IReadOnlyList<T>`, `IEnumerable<T>`, `ICollection<T>`, `IReadOnlyCollection<T>`,
`HashSet<T>`, and `Dictionary<TKey,T>`/`IDictionary<TKey,T>`/
`IReadOnlyDictionary<TKey,T>`. Standard scalar mappings also include `char`,
`Guid`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan` and `Uri`. `long`, `ulong` and `decimal` use invariant decimal **strings**
in JSON and the generated TypeScript `DecimalString` alias. Integer JSON numbers
are rejected for 64-bit types. Enums use exact declared names, including aliases
on input; output uses the first name for an aliased value. Unknown enum values
are rejected. Dates/UUIDs use JSON strings and are represented as TypeScript
strings. `DateOnly` uses invariant `yyyy-MM-dd`; `TimeOnly` uses
`HH:mm:ss` with up to seven fractional digits, writing only significant fraction
digits. `TimeSpan` uses the invariant constant (`c`) form, including signed day
and tick ranges. Readers use the corresponding `TryParseExact` APIs and reject
wrong JSON kinds or invalid/out-of-range strings. `Uri` accepts relative or
absolute strings and writes `OriginalString`, preserving source spelling and
escaping. `char` accepts exactly one non-surrogate UTF-16 code unit, including
NUL; astral pairs, standalone surrogates and empty/multiple characters fail.
The schema records the character length/range and uses `date` for `DateOnly`;
`dotnet-timeonly`, `dotnet-timespan` and `dotnet-uri` are format annotations for
these .NET formats, not claims of RFC time/ISO duration validation.
Binary transfer uses a binary endpoint rather than an implicit DTO codec.

Standard sequence interfaces deserialize to a `List<T>`; `HashSet<T>` uses its
CLR default equality and accepts duplicate JSON input values, collapsing values
that compare equal. Output enumerates the declared sequence and disposes its
enumerator. Sequence types use `ReadonlyArray<T>` and an array schema in both
directions; output order follows the collection's enumeration. The schema does
not claim `uniqueItems`: distinct CLR objects can serialize to equal JSON even
inside a set. Arbitrary collection subclasses, other collection families and
nongeneric interfaces are not inferred.

Unconfigured endpoints retain the independent exact named-enum and decimal-string
rules above. A **declared** context `NumberHandling` (including explicit Strict
zero), or a numeric member/type `[JsonNumberHandling]`, opts into the corresponding
STJ numeric wire behavior. Member attributes override the owning DTO's attribute,
then the selected context. A nested DTO starts its own type/context policy;
a base DTO's attribute does not implicitly become a derived DTO's policy. Numeric
member overrides apply to a numeric scalar/nullable or an adopted collection of
numeric elements/string-key numeric dictionary values. Other member types and
nested collection overrides and byte-array member number overrides are diagnosed. Policies qualify the generated wire
nodes, including collection elements, and count toward the wire type limit.

Configured numbers use cached, statically closed built-in converter metadata,
not runtime serializer discovery or a second generator pass. `AllowReadingFromString`
adds string input; `WriteAsString` produces string output; named floating-point
literal handling describes `NaN`, `Infinity` and `-Infinity` strings where
applicable. The actual built-in converter enforces lexical rules, ranges and
flag interactions. TypeScript/schema describe input and output separately.
Configured `long`, `ulong` and `decimal` can use JSON numbers: this explicitly
trades away the default JS precision protection, and their TypeScript type is
`number` in numeric mode. The schema's `integer64: "per-node"` and
`defaultInteger64: "decimal-string"` distinguish configured and default encodings.

Explicit `UseStringEnumConverter=false` selects numeric enum input/output;
`true` or a type/member `[JsonConverter(typeof(JsonStringEnumConverter<MyEnum>))]`
uses that statically closed built-in converter. Context enum choices remain a
fallback at each enum leaf: an enum type converter takes precedence inside arrays,
lists, sets, dictionaries and nullable elements just as it does directly.
Integer fallback, aliases,
case-insensitive ordinary names, composed flags and unknown numeric values follow
the referenced STJ version. A target-provided `[JsonStringEnumMemberName]` is
supported; in the absence of an explicit context enum choice, that attribute
opts the enum into the built-in string mode. Configured string-enum input is
`string | number`, because its accepted spelling is wider than literal names.
Non-flags output lists declared wire names plus `number`; flags output is
`string | number`. Validation still occurs in the converter. Other converters,
runtime option mutations and non-generic enum factories are diagnosed or require
manual static metadata plus a frontend descriptor. This is not general serializer
or retired-emitter parity.

String dictionary keys use ordinal identity, remain unchanged on the wire and may include
names such as `__proto__`. Signed and unsigned 8-, 16-, 32- and 64-bit integer
keys use invariant decimal property names. Out-of-range and duplicate keys
(including `"1"` and `"01"` for an integer key) are rejected. Their TypeScript
contract is `Readonly<Record<string,T>>`, and the schema describes the value under
`additionalProperties`. These contracts describe the statically declared DTO
shape: runtime-derived properties are not discovered. For a custom converter or
a polymorphic hierarchy outside the strict tagged mapping below, register the endpoint manually
with its source-generated `JsonTypeInfo<T>` and maintain an explicit frontend
descriptor/schema. This alternative is static/AOT-safe but is not an automatic
frontend-generation or legacy-compatibility pass. Input/output contracts remain directional even when an endpoint uses the same
CLR DTO for both.

An abstract class or interface with `[JsonPolymorphic]` and explicit
`[JsonDerivedType(typeof(Variant), tag)]` mappings generates a tagged TypeScript
union and matching closed `oneOf` schema. Tags are exact strings or signed
32-bit integers; `"1"` and `1` select distinct variants. The discriminator is
`$type` unless `TypeDiscriminatorPropertyName` names it. Each leaf must be
an accessible sealed concrete object class assignable to the root. In the
independent codec, an intermediate abstract class or interface can declare
another tagged mapping with a distinct discriminator. A leaf has exactly
one path from a given root. For example, a sparrow has both
`{"kind":"bird","species":"sparrow"}` tags in the same object. Its members
use the same directional requiredness, constructor, omission and naming rules
as ordinary DTOs.
Closed generic variants, inherited members, nullable roots, collection elements
and recursive root references are supported. Input may place the discriminator
anywhere; output writes it first. Missing, repeated or unknown tags, extra members
and unregistered runtime subtypes fail rather than selecting a fallback.

Tagged roots may declare valid `JsonNumberHandling` flags 0–7. As in verified
framework JSON 8 / JSON 10 metadata, a polymorphic root's numeric policy does not
become the concrete variant's policy. The variant's own type attribute controls
its numeric members, including inherited members; an explicit member attribute
takes precedence, followed by the selected context. Nested DTOs start their own
type/context scope, while numeric collection members use their owning variant's
policy. Root annotations alone do not replace independent unset decimal-string
encoding. Select an explicit numeric context/type/member policy for native STJ
numbers or string-number flags. Direct variant endpoints have the same effective
member policies and do not acquire the union discriminator. Invalid root flags
remain diagnosed.

Concrete roots, untagged/duplicate mappings, fallback modes, repeated discriminator
keys, collection roots/variants, reserved `$id`/`$ref`/`$values` discriminator
names and discriminator/member collisions are diagnosed. Arbitrary converters and runtime context modifications are not inferred. The
generator's codecs define this wire contract; this is not general System.Text.Json
serializer parity. Each JSON policy group allows 2,048 distinct wire types.
Nesting and constructed type-argument graphs have separate limits of 128, so expanding generic recursion fails
with a diagnostic instead of unbounded generation.
Custom collection classes implementing `IEnumerable` or `IAsyncEnumerable<T>`
also require an explicit object wire DTO; their CLR properties are not inferred
as a replacement for a serializer's collection contract.

For static plugin registration, reference `NetWiv.Desktop.Extensions`:

```csharp
internal static class Plugins
{
    [DesktopPlugin]
    internal static void Register(NetWiv.Desktop.Extensions.DesktopPluginRegistry registry)
        => registry.Add(new MyPlugin(/* explicit trusted configuration */));
}

// NetWiv.Desktop.Generated.DesktopPlugins.Register(plugins);
// plugins.Install(builder);
```

Generated JSON metadata uses `JsonMetadataServices.CreateValueInfo<T>` and
generated `JsonConverter<T>` implementations, with an empty resolver. No runtime
serializer discovery or second source-generator pass is required. The compiler
output `NetWivDesktopFrontendContract.g.cs` includes a versioned base64 JSON
payload containing `typescript` and `schema` strings. The Desktop build task
extracts these compiler outputs into `endpoints.ts` and `endpoints.schema.json`;
it does not inspect a NativeAOT binary. Removing every endpoint emits a fresh
empty contract so previous declarations are overwritten.

Diagnostics are `NWD001` (signature), `NWD002` (duplicate ID), `NWD003`
(unsupported DTO) and `NWD004` (static plugin hook). Diagnostic tests run with
`dotnet test tests/NetWiv.Desktop.Generators.Tests -c Release`. The generated
consumer runs with reflection serialization disabled:

```sh
dotnet run --project tests/NetWiv.Desktop.Generators.Consumer -c Release
node tests/NetWiv.Desktop.Generators.Consumer/verify-typescript.mjs
dotnet publish tests/NetWiv.Desktop.Generators.Consumer -c Release -r win-x64 -p:PublishAot=true
```

An exact JSON property named `constructor` has a TypeScript structural typing
limit: an ordinary object without that own property still inherits a
Function-valued `constructor`. Thus `{}` cannot satisfy `{ constructor?: number }`.
Optional declarations include `globalThis.Function` to represent the inherited
value when the key is absent. Use `Object.hasOwn(value, "constructor")` and
narrow the value before reading it. Functions are not JSON values. Schema
and the wire codec still require the declared JSON type for a present key.
Required canonical keys retain their declared type.

For an existing wire format, register the endpoint with explicit static
source-generated `JsonTypeInfo` metadata and provide a manual frontend descriptor.
The maintained `ManualConstructorProperty`/`manualConstructor` consumer uses
`Readonly<Record<string, unknown>>` input plus `manualConstructorArguments`, which
validates own keys and the int32 value before invocation; its output has a
required numeric `constructor`. This broad input type alone does not validate
the DTO: the helper rejects wrong explicit values and the native metadata also
checks them. Alternatively use an explicit different `JsonPropertyName` or make
the property required when that is the intended wire contract. No exact optional
numeric structural DTO type is claimed for the manual path.

Execute the published consumer on the target OS as well. Its headless backend
exercises guest dispatch, cancellation, static plugin construction, typed stream
serialization, binary stream disposal, inherited/included-field DTOs, closed generic
and recursive tagged unions, strict tag rejection, explicit context naming/field
policies, modern member ignore directions, conditional output omission, init and
constructor defaults, extension-data collisions/depth/lifetime, standard date/time/URI/character boundaries, standard collection interfaces, set
equality, output enumerator disposal and string dictionary key semantics. The main policy consumer explicitly references a modern
System.Text.Json package to exercise its directional enum; production generator
and runtime packages retain the .NET 8 baseline without adding that dependency. Separate manually registered custom-converter and
polymorphic fixtures prove the explicit metadata alternative, and are absent
from the automatic schema. The Node check consumes the actual synthetic runtime
JSON and checks it against the generated/explicit TypeScript declarations and
the desktop SDK. It needs the desktop API's local TypeScript dependency and built
declarations. When building with `dotnet --artifacts-path`, pass the same output
directory as the Node check's optional argument so it runs that consumer binary.
These tests do not establish native WebView
or interactive desktop acceptance. The same consumer supports package-only
references with `UseDesktopPackages=true` and `DesktopPackageVersion=<version>`
after restoring from a feed containing Desktop, Extensions and Generators.

A separate numeric/enum oracle consumer uses the framework .NET 8 JSON assembly
without a JSON package dependency. It checks flags 0–7, all numeric widths,
member/type/context precedence, nested and inherited DTO scope, standard numeric
collections, enum aliases/flags/integer fallback, and actual runtime JSON against
its directional TypeScript/schema. Shared readonly-policy cases also run against
framework JSON 8 and the main consumer's JSON 10 source-generated metadata,
including independent property/field flags, constructor-bound input, collection
exceptions, member overrides, init accessors, byte arrays and skipped getters.
Named General/Web presets and explicit overrides run against both JSON versions;
Strict, its overrides, generic/oblivious member nullability, required nullable
constructor arguments and context directional defaults run against JSON 10.
Preset fixtures compare actual metadata, dispatch, TypeScript and schema,
including intentional JavaScript numeric precision exposure and the static
extension-collision diagnostic. Both consumer projects disable reflection
serialization. Run and publish it independently:

```sh
dotnet run --project tests/NetWiv.Desktop.Generators.Numeric.Consumer -c Release
node tests/NetWiv.Desktop.Generators.Numeric.Consumer/verify-typescript.mjs
dotnet publish tests/NetWiv.Desktop.Generators.Numeric.Consumer -c Release -r win-x64 -p:PublishAot=true
```
