# NetWiv.Desktop.Integration

Independent .NET application identity, per-user registration, activation parsing,
explicit restart and single-instance forwarding. It implements the new desktop
core's restart interface. This package references neither the retired
NetWiv.Core/plugin contract nor Rust, and uses static NativeAOT-compatible APIs.

```csharp
var identity = new DesktopAppIdentity("org.example.editor", "Editor", installedExecutable);
var declaration = new AppIntegrationDeclaration(
    protocols: ["example-editor"],
    fileAssociations: [new(".example", "application/x-example", "Example document")],
    autostartArguments: ["--background"]);

var admission = await SingleInstanceSession.StartOrForwardAsync(identity,
    new LaunchActivation(args, Environment.CurrentDirectory));
if (admission.Forwarded) return;
await using var instance = admission.Primary!;
await using var activation = new SingleInstanceActivation(instance, declaration,
    initialActivation: new LaunchActivation(args, Environment.CurrentDirectory));
// Register activation in builder.Lifecycles before Build(), then subscribe to
// session.Reopened / session.OpenedUrls inside application.Run's startup callback.
// Set builder.ExitOnLastWindowClose = false for a windowless resident application.

var plan = RegistrationPlans.Create(identity, declaration, IntegrationPlatform.Windows);
// Inspect plan.Artifacts before applying in response to an explicit app/user action.
var registration = new AppRegistration(new UserRegistrationStore());
registration.Apply(plan);
bool applied = registration.IsApplied(plan);
// registration.Remove(plan) removes only unchanged artifacts owned by this installation.
```

Use the installed executable's absolute path. Framework-dependent applications
may set `fixedArguments` to the installed managed assembly path when the executable
is a `dotnet` host. Fixed arguments and activation arguments remain distinct.
`CreateStartInfo` uses `ProcessStartInfo.ArgumentList` and never passes activation
data through a shell. App IDs are ASCII reverse-DNS identifiers; declarations
validate lower-case application protocols/extensions and structured MIME types. Built-in
web/file/script schemes cannot be claimed. `ActivationParser` accepts only
declared protocol/file targets, resolves files against an explicit absolute
working directory, and rejects unknown switches. It does not open or execute
anything. Hosts must consume their own fixed/startup switches before treating
remaining arguments as open targets.

The toolchain declaration corresponds to `application.integration.protocols`,
`fileAssociations[{extension,mimeType,description?}]` and
`autostart:{arguments:[]}`. A null `AutostartArguments` omits autostart; an empty
list explicitly enables startup without additional arguments. `Capabilities`
returns an `IntegrationSupport` value describing available API behavior, not a
claim that a platform's desktop acceptance tests passed.

## Registration and ownership

Creating a plan has no side effects. Artifacts are inspectable registry values
or files. `AppRegistration` holds a cooperating-writer lock and stores a private
ownership receipt needed to inspect/remove the exact values it wrote. This is
functional registration state, not an environment inventory or validation report.
The owner fingerprint binds application ID, installed executable path and fixed
arguments. Renaming display text preserves ownership; relocating an executable
requires removing the old installation's registration first.

An occupied value without a matching receipt is rejected even when its bytes
happen to match. Updates/remove operations verify the previous written bytes;
external changes are preserved and reported as conflicts. Ordinary write and OS
cache-refresh failures roll back earlier mutations. Rollback rechecks each
current value before restoring it and preserves concurrent external changes,
reporting incomplete rollback through `AggregateException`.

This is not a crash-atomic transaction across OS stores. Abrupt process exit or
power loss may leave partial artifacts; there is no persistent recovery journal.
The private state directory and installation directories must be trusted, without
symlink aliases or hostile same-user modification. The file lock coordinates
users of this component, not unrelated registry editors or installers. Windows
inherits the user's directory/registry ACL. Unix state directories require mode
0700; new files use 0600. Existing non-private state directories are rejected,
not silently chmodded. File replacement does not promise power-loss durability
of directory metadata on every filesystem.

`IUserRegistrationStore` allows test storage or installer-controlled adapters.
`UserRegistrationStore` implements files and HKCU string values. Its optional
registry prefix and `IntegrationLocations` allow isolated synthetic test roots;
production callers should normally use the actual per-user locations.

### Windows

- HKCU `RegisteredApplications`/`Capabilities` advertises app-specific protocol
  and file ProgIDs; `.extension/OpenWithProgids` adds an Open With candidate.
- No `UserChoice`, default extension value, or protocol default is replaced.
  Registering a candidate does not make the app the user's selected default.
- HKCU Run uses the application identifier for the owned startup value and
  quotes each literal argument using Windows command-line rules.
- Association changes notify the shell using `SHChangeNotify`.
- Unregistration deletes exact owned values, then removes only empty keys.
- Set `WindowsNotificationShortcut = true` in the existing declaration's object initializer to include
  an owned Start menu shortcut in the same explicit registration transaction.
  Its target/fixed arguments come from `DesktopAppIdentity`, and its genuine
  `System.AppUserModel.ID` is `identity.Identifier` (at most 128 characters).
  Call `AppRegistration.Apply` before sending with that ID in
  `NotificationOptions.ApplicationId`. Construction and service startup never
  install a shortcut. Existing externally owned or edited shortcuts are preserved.
  `IntegrationLocations.WindowsProgramsDirectory` permits an explicit trusted
  destination; normally leave it null for the current user's Programs folder.
  A synthetic destination verifies serialization and ownership, not Shell indexing
  or visible notification delivery. Installers should provision the shortcut.
  This does not register a COM notification activator: notification activation
  and Action Center interaction remain unsupported by this registration API.
  Keep all desired protocols, file associations and autostart settings in this
  combined plan: applying another plan for the same identity replaces its owned
  artifact set rather than adding an independent registration.

Windows shell handler commands necessarily use a quoted `%1` template stored in
the registry. This is an OS registration format, not `cmd.exe` interpolation.
Treat incoming targets as untrusted input and validate them with application
policy. `IsApplied` checks ownership and registration bytes; OS startup policy,
user choices, and Startup Apps controls can still override launch behavior.

### Linux

- An app-ID-named desktop entry advertises `x-scheme-handler/*` and file MIME
  candidates; a shared-mime-info XML file maps declared extensions.
- `update-desktop-database` and `update-mime-database` refresh only the selected
  user data directories. Missing/failing utilities are failures and trigger
  rollback. Utility execution uses argument lists, drains both output streams,
  has a timeout, and never invokes a shell.
- Autostart uses an app-ID-named desktop entry under user config/autostart.
- Desktop `Exec` escaping handles both string and command quoting layers,
  literal percent signs, dollar signs and backticks. `%U` appears once outside
  quotes, as required by the desktop-entry format.
- No `mimeapps.list`, `xdg-mime default`, or desktop-selected default is changed.

### macOS

Autostart is an owner-tagged LaunchAgent plist with a `ProgramArguments` array
and `RunAtLoad`. Installation/removal affects a subsequent login; this API does
not implicitly bootstrap an agent now, stop an existing process, or modify
system launch domains. OS/user login-item policy can override startup behavior.

Protocol/document candidates belong to the signed .app's XML Info.plist. The
bundler must emit `CFBundleURLTypes`/`CFBundleDocumentTypes`. Runtime plan creation
rejects attempts to rewrite those handlers. `ValidateMacBundle` checks the app ID,
installed executable, declared protocols and extension/MIME mappings.
`RegisterMacBundle` then verifies the existing code signature using `codesign`
and calls public LaunchServices `LSRegisterURL` through a source-generated ABI.
It does not edit the signed bundle, select defaults, or use private tools.
There is no supported symmetric runtime protocol removal API; uninstalling the
owned bundle is a packaging concern. LaunchServices registration is not covered
by the file/registry rollback transaction. Binary-format Info.plist input is not
supported by this validator; the NetWiv bundle path supplies XML.

## Single-instance transport

The versioned instance namespace hashes a domain separator, application
identifier and OS user identity with SHA-256. The pipe basename is `nw1-` plus
22 Base64URL characters retaining 128 digest bits; the presence lock uses the
full digest. The compact basename fits the usual macOS temporary-directory
budget after .NET adds its `CoreFxPipe_` prefix. On Unix the complete UTF-8 socket
path is checked against the running runtime's native limit, including its NUL
terminator, before creating instance state. A genuinely longer temporary path
fails explicitly with `PathTooLongException`; the component never redirects to
another directory or changes `TMPDIR`. Configure the process OS temporary
directory before startup and keep it stable while the process runs.

A private per-user presence lock elects one process; a second process
uses a named pipe with `PipeOptions.CurrentUserOnly` on both ends. Authentication
is enforced by the platform's .NET pipe transport, not by a claimed username in
the message. The protocol has a bounded little-endian length frame, strict UTF-8,
at most 128 arguments, bounded strings, and at most 64 KiB of body bytes.

The listener admits at most 32 queued activations. The one-byte acknowledgement
confirms admission to that bounded queue, not completed application execution.
Overflow is reported to the secondary process. Malformed/truncated/oversized
messages are rejected without stopping the primary listener. Connect/read/write
operations time out after five seconds. Disposal cancels pending I/O, completes
the channel, waits for the listener, and releases the presence lock; concurrent
disposal calls wait for the same completion. A replacement primary can start
after disposal. Retained empty lock files avoid inode deletion races.
All processes for the same application/user must use the same instance state
directory. The exclusive lock prevents ordinary competing primary listeners;
the runtime's existing stale Unix socket replacement remains enabled so a killed
primary can be restarted after the OS releases its lock. This assumes a trusted
same-user environment; it does not promise protection against a hostile process
running as that user or against deliberately inconsistent state directories.

The session also explicitly implements the new core's `IDesktopLifecycle`.
Register either the primary instance for manual consumption, or its
`SingleInstanceActivation` adapter for application event delivery, in
`builder.Lifecycles` before building. Their StopAsync releases the pipe and
presence lock before the native pump returns. This is required when enabling
restart: otherwise the new process may forward its launch to the stopping
primary and exit. Keep the outer await-using as well to cover build/startup
failures before lifecycle registration runs.

The first launch remains with the caller; only subsequent launches appear on
`Activations()`. The transport never exits a process or dispatches UI work.
Current-user authentication does not protect against a compromised process
running as that same user. Other-user attack
testing, alternate network filesystems, real login replay and desktop default
selection are separate acceptance checks.

### Application reopen and URL batches

`SingleInstanceActivation` owns the primary transport and consumes it exclusively.
Do not also enumerate `instance.Activations()`. Construct the adapter in trusted
host composition, then register it as a lifecycle. Construction and startup
reject an ambient document lease. Lifecycle startup starts the consumer without
waiting for readiness; delivery begins only after the application's startup
callback completes, allowing that callback to install event handlers first.
Startup failure or session shutdown cancels waiting and releases the instance.

The optional `initialActivation` is snapshotted at construction and delivered
once, before forwarded launches. Omit it when the application handles initial
arguments separately. The host must consume fixed/application switches before
supplying open-target arguments. Every launch is validated against the supplied
declaration as a whole. A valid empty launch raises `Reopened`; otherwise one
`OpenedUrls` batch preserves protocol and file argument order. Declared files
become absolute file URIs resolved against the sender's working directory.
The parsed `ActivationTargets.OrderedTargets` exposes this order alongside its protocol
and file lists. A file URI grants no filesystem or document capability, and the
adapter never opens, reads, evaluates or executes a target.

Invalid declared-target batches raise `Rejected` on the UI thread and are
discarded as a whole; subsequent launches continue. All application callbacks
use ordinary UI admission without inherited document or system cleanup
authority. The consumer awaits each delivery before reading the next launch,
retaining transport backpressure rather than moving its queue into the UI
dispatcher. Subscriber exceptions stop the application and are reported during
owned lifecycle teardown. Transport acknowledgement still means queue admission,
not successful parsing or completed application work.

Windows registration launches the configured executable with one target;
Linux desktop entries support `%U` batches. Subsequent processes forward those
arguments through the same per-user transport. A launch without targets is the
portable reopen request; ordinary native window-focus changes are not reopen
requests. Use `ExitOnLastWindowClose = false` to remain available after all
windows close. Application event handlers choose whether to restore or create
a window; event delivery does not promise OS foreground-focus permission.

## Explicit restart

`DesktopRestartHandler` implements `IDesktopRestartHandler` from the new desktop
core. Configure it explicitly on the application builder. `CreatePlan` snapshots
user arguments; the handler validates that the plan's normalized executable is
the one bound to `DesktopAppIdentity`, then appends those arguments after the
identity's immutable fixed arguments using `ArgumentList`. It cannot select an
arbitrary executable and never invokes a shell. The core invokes it only after
the native event pump has returned. The handler reports process creation failure;
it does not claim readiness of the restarted application's UI. The functional
runner restarts only its synthetic child fixture and checks literal argument
delivery; it never restarts the running development application or tools.

## Functional checks

```powershell
dotnet run --project tests/NetWiv.Desktop.Integration.Tests -c Release
dotnet publish tests/NetWiv.Desktop.Integration.Tests -c Release -r win-x64 -p:PublishAot=true -o artifacts/integration-aot
./artifacts/integration-aot/NetWiv.Desktop.Integration.Tests.exe
```

Use the host RID on Linux/macOS. `NetWivTestFramework=net10.0` allows the net8
library to be exercised by an installed .NET 10 consumer runtime. Tests cover
ownership conflicts, partial-write/refresh rollback, preservation of concurrent
external changes, real isolated HKCU/file storage, Linux MIME cache utilities and
desktop validation, synthetic bundle validation, same-user subprocess forwarding,
bad frame recovery, queue overflow, concurrent shutdown and replacement primary.
Activation fixtures also cover startup readiness, initial argument ownership,
ordered protocol/file batches, atomic rejection, sequential UI backpressure,
startup cancellation and subscriber-failure teardown.
Pipe regressions cover the compact identity and app/user separation, a synthetic
Apple temporary-path budget, exact native byte boundaries including multibyte
text, and recovery after terminating the owned primary child process.
They use synthetic temporary files and a dedicated temporary HKCU prefix; they
do not change actual login defaults or default file/protocol handlers.

Primary sources: [Windows application registration](https://learn.microsoft.com/en-us/windows/win32/shell/app-registration),
[desktop Exec rules](https://specifications.freedesktop.org/desktop-entry/latest/exec-variables.html),
[.NET pipe options](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.pipeoptions),
[.NET Unix pipe path rules](https://github.com/dotnet/runtime/blob/v8.0.21/src/libraries/System.IO.Pipes/src/System/IO/Pipes/PipeStream.Unix.cs),
[native Unix socket byte limit](https://github.com/dotnet/runtime/blob/v8.0.21/src/libraries/System.Net.Sockets/src/System/Net/Sockets/UnixDomainSocketEndPoint.cs).
