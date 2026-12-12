# Desktop functional replacement coverage

Generated from [the maintained inventory](desktop-replacement-coverage.json) by `node scripts/desktop-replacement-coverage.mjs --write`. Validate with `--check`; run its integrity regressions with `node --test tests/desktop-coverage/inventory.test.mjs`.

The fixed baseline is `c9ca245`. The denominator contains **106 adopted use cases**, not declarations, crate names or source lines. API/configuration/storage redesign is allowed. A retired behavior remains visible and receives no replacement credit. Mobile, updater runtime, notarization expansion and official macOS x64 are outside scope.

**Replacement rate** = fully implemented / applicable adopted cases. Partial/unsupported/retired cases receive zero credit. **Behavior-validation rate** = fully implemented cases whose component-appropriate target-OS execution modes passed / the same denominator. Each case declares native UI, native ABI, managed runtime or build tooling acceptance. Managed/AOT consumer execution can validate generated codecs or headless logic; fake native drivers cannot validate a native UI case. Native UI validation is also reported separately. These are maintained capability classifications, not retained per-run reports.

Source references identify review entry points; the validator checks that they still exist. The baseline commit must be available locally (a shallow CI checkout must fetch that commit). A symbol match does not prove the behavior. Gate references describe executable checks or explicitly missing acceptance. Broad use cases require all behavior in the sentence; every partial case still needs a focused assertion review. Linux X11 and native Wayland are distinct targets; minimum macOS and physical desktop acceptance remain separate from generic native execution.

| Target | Implemented / denominator | Replacement | Behavior validated / denominator | Validation | Native UI validated / native UI cases | Partial | Missing | Unsupported/retired |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| windows-x64 | 96/104 | 92.3% | 74/104 | 71.2% | 31/57 (54.4%) | 7 | 0 | 1 |
| linux-x11-x64 | 94/103 | 91.3% | 70/103 | 68.0% | 28/57 (49.1%) | 8 | 0 | 1 |
| linux-wayland-x64 | 91/103 | 88.3% | 67/103 | 65.0% | 25/57 (43.9%) | 9 | 0 | 3 |
| macos-arm64 | 93/104 | 89.4% | 60/104 | 57.7% | 19/57 (33.3%) | 10 | 0 | 1 |

Combined platform-case replacement: **374/414 (90.3%)**. Combined execution: **271/414 (65.5%)**. Minimum platform replacement: **88.3%**; minimum platform execution: **57.7%**. These unweighted counts describe this fixed use-case inventory, not a percentage of every conceivable desktop feature.

| Component | Windows implemented / cases (validated) | X11 implemented / cases (validated) | Wayland implemented / cases (validated) | macOS implemented / cases (validated) |
| --- | --- | --- | --- | --- |
| runtime | 8/8 (8) | 8/8 (7) | 8/8 (7) | 8/8 (6) |
| ipc | 7/7 (7) | 7/7 (7) | 7/7 (7) | 7/7 (7) |
| security | 3/3 (3) | 3/3 (3) | 3/3 (3) | 3/3 (3) |
| assets | 3/3 (3) | 3/3 (3) | 3/3 (3) | 3/3 (3) |
| window | 7/9 (3) | 6/9 (1) | 4/9 (1) | 6/9 (1) |
| webview | 6/8 (6) | 7/8 (6) | 7/8 (6) | 6/8 (2) |
| menu | 2/3 (1) | 2/3 (1) | 2/3 (1) | 2/3 (1) |
| tray | 2/2 (0) | 1/2 (1) | 1/2 (0) | 0/2 (0) |
| services | 13/13 (6) | 13/13 (6) | 13/13 (5) | 13/13 (2) |
| vault | 3/3 (3) | 3/3 (3) | 3/3 (3) | 3/3 (3) |
| extensions | 20/20 (16) | 20/20 (15) | 19/20 (15) | 20/20 (15) |
| frontend | 3/4 (2) | 3/4 (1) | 3/4 (1) | 3/4 (1) |
| blazor | 1/2 (1) | 1/2 (1) | 1/2 (1) | 1/2 (1) |
| toolchain | 16/16 (14) | 16/16 (14) | 16/16 (13) | 16/16 (14) |
| packaging | 2/3 (1) | 1/2 (1) | 1/2 (1) | 2/3 (1) |

Cells show implementation / validation: I = implemented, P = partial, M = missing, U = OS unsupported, R = explicitly retired; V = all required component-appropriate execution modes verified, T = tested subset without full acceptance, B = blocked, — = unverified or pre-existing format/signing not applicable. V follows the acceptance class and never turns a managed fake into native UI evidence. Unsupported Wayland behavior stays in its denominator.

| Stable ID | Adopted behavior | Acceptance | Windows | X11 | Wayland | macOS | Gates |
| --- | --- | --- | --- | --- | --- | --- | --- |
| APP-LOOP | Create an application, enter one OS UI loop, dispatch work and return after deterministic cleanup. | native-ui; managed+aot | I / V | I / V | I / V | I / V | core, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke |
| APP-DISPATCH | Worker mutations complete after UI application; admission, bounded queues, reentrancy and stop have one terminal result. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | core, core-windows, core-macos-arm64, core-linux-x11-x64, core-linux-wayland-x64 |
| APP-CLOSE | User close can veto/defer; forced application shutdown terminates pending work and closes exactly once. | native-ui; managed+aot | I / V | I / V | I / V | I / V | core, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke, macos-close-policy |
| APP-RESIDENT | Keep a windowless/tray application alive after the last window closes and exit explicitly. | native-ui; managed+aot | I / V | I / V | I / V | I / V | core, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke |
| APP-STATE | Register typed shared application state/services with owned disposal. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-runtime, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| APP-VISIBILITY | Show/hide the application and its platform activation/Dock policy. | native-ui; managed+aot | I / V | I / T | I / T | I / — | required-runtime, windows-smoke, linux-x11-smoke-app-visibility, linux-wayland-smoke-app-visibility |
| APP-RESTART | Restart a published/installed application with correct arguments and executable ownership. | native-ui; managed+aot | I / V | I / V | I / V | I / V | required-runtime, windows-published-restart, linux-x11-smoke, linux-wayland-smoke, macos-published-restart |
| APP-REOPEN | Deliver trusted native application reopen and opened-URL batches to a running or resident app. | native-ui; managed+aot | I / V | I / V | I / V | I / — | required-runtime, windows-smoke, linux-x11-smoke, linux-wayland-smoke |
| IPC-TYPED | Roundtrip source-generated JSON DTOs through authorized browser ingress, including errors and unknown endpoints. | native-ui; managed+aot | I / V | I / V | I / V | I / V | core, desktop-api, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke |
| IPC-AUTHORITY | Reject unauthorized origins, forged capabilities, subframes and stale document side effects/replies. | native-ui; managed+aot | I / V | I / V | I / V | I / V | core, desktop-api, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke, macos-ipc-checks, core-macos-arm64, protocol-macos-arm64, macos-binary-replies |
| IPC-CANCEL | Cancel/document-close requests and reject duplicate IDs with exactly one terminal owner. | native-ui; managed+aot | I / V | I / V | I / V | I / V | core, desktop-api, windows-smoke, linux-x11-smoke, linux-wayland-smoke, protocol-linux-x11-x64, protocol-linux-wayland-x64, core-linux-x11-x64, core-linux-wayland-x64, macos-ipc-checks, core-macos-arm64, protocol-macos-arm64, macos-binary-replies |
| IPC-BINARY | Transfer binary request/response bytes exactly, including empty and large payloads, with typed client results, bounded memory and correct cancellation/cleanup. | native-ui; managed+aot | I / V | I / V | I / V | I / V | required-ipc, protocol-windows, desktop-api, windows-smoke, linux-x11-smoke, linux-wayland-smoke, protocol-linux-x11-x64, protocol-linux-wayland-x64, protocol-macos-arm64, macos-ipc-checks, core-macos-arm64, macos-binary-replies |
| IPC-STREAM | Bound ordered channel/stream backpressure; handle slow consumers, duplicate/gap, terminal close and navigation. | native-ui; managed+aot | I / V | I / V | I / V | I / V | required-ipc, protocol-windows, desktop-api, windows-smoke, linux-x11-smoke, linux-wayland-smoke, protocol-linux-x11-x64, protocol-linux-wayland-x64, protocol-macos-arm64, macos-ipc-checks, core-macos-arm64, macos-binary-replies |
| IPC-EVENTS | Listen/once/emit to application, selected windows and WebViews; unlisten and document disposal remove listeners. | native-ui; managed+aot | I / V | I / V | I / V | I / V | required-ipc, bindings-windows, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-ipc-checks |
| IPC-RESOURCES | Own guest resources; stale or duplicate close cannot destroy a replacement live object, and navigation releases document resources. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-ipc, bindings, bindings-windows, bindings-macos-arm64, bindings-linux-x11-x64, bindings-linux-wayland-x64 |
| SEC-PERMISSIONS | Explicit allow/deny capability policy and scoped endpoint registration; deny wins over allows. | native-ui; managed+aot | I / V | I / V | I / V | I / V | core, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke |
| SEC-FILE-SCOPE | Grant/revoke/deny file and directory scope dynamically and enforce boundaries at operation time. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-security, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| SEC-ISOLATION | Require trusted payload approval/rewriting outside document control before any privileged endpoint producer executes, preserving grants, native identity, bounds and cancellation. | native-ui; managed+aot | I / V | I / V | I / V | I / V | policy-managed, required-security, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke, core-windows, macos-request-policy, core-macos-arm64 |
| ASSET-BUNDLE | Serve immutable bundled assets with correct MIME, CSP, method/origin/path/error boundaries and size budgets. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | assets, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke, assets-windows, assets-macos-arm64, assets-linux-x64 |
| ASSET-PROTOCOL | Complete custom async resource handlers and cancel pending response ownership on navigation/close. | native-ui; managed+aot | I / V | I / V | I / V | I / V | windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke |
| ASSET-FILE-RANGE | Serve allowed external files with Range/HEAD/status behavior without leaking forbidden paths. | native-ui; managed+aot | I / V | I / V | I / V | I / V | required-assets, assets-windows, windows-smoke, linux-x11-smoke, linux-wayland-smoke, linux-x11-smoke-file-assets, linux-wayland-smoke-file-assets, macos-file-assets |
| WIN-CREATE | Create, find and close multiple titled windows with size/visibility options and rollback failed creation. | native-ui; managed+aot | I / V | I / V | I / V | I / V | core, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke, linux-x11-x64-focus-policy, linux-wayland-x64-focus-policy, windows-focus-policy |
| WIN-GEOMETRY | Read/mutate client/outer geometry and distinguish logical/physical units at noninteger DPI. | native-ui; managed+aot | I / T | I / T | I / T | I / — | required-window, windows-smoke, linux-x11-smoke, linux-wayland-smoke |
| WIN-STATES | Minimize, maximize and fullscreen; restore previous normal bounds/decorations and report OS-observed state. | native-ui; managed+aot | I / V | I / T | I / T | I / — | required-window, windows-smoke, linux-x11-smoke, linux-wayland-smoke |
| WIN-FLAGS | Apply decorations, resizability, enabled, topmost and min/max size constraints during creation and mutation. | native-ui; managed+aot | I / V | I / T | P / T | I / — | required-window, windows-smoke, linux-x11-smoke, linux-wayland-smoke |
| WIN-POSITION | Move/center windows relative to actual monitor/work-area coordinates, including negative coordinates. | native-ui; managed+aot | I / T | I / — | U / — | I / — | required-window, windows-smoke |
| WIN-MONITORS | Enumerate primary/current/available monitors and react to monitor/DPI changes. | native-ui; managed+aot | I / — | I / T | I / T | I / — | required-window, linux-x11-smoke, linux-wayland-smoke |
| WIN-FOCUS-INPUT | Focus/input/IME/drag-drop lifecycle preserves native ordering and reports focus and drag events. | native-ui; managed+aot | I / T | P / T | P / T | P / T | required-window, linux-x11-smoke, linux-wayland-smoke, windows-smoke, macos-negative-focus-policy, macos-native-negative-focus-policy, linux-x11-x64-focus-policy, linux-wayland-x64-focus-policy, windows-focus-policy, macos-focus-entry, macos-active-focus-policy |
| WIN-EFFECTS | Apply supported transparency/shadow/platform effects with explicit capability failures. | native-ui; managed+aot | P / — | P / — | P / — | P / — | required-window |
| WIN-PLATFORM-OPTIONS | Honor adopted parent/owner, taskbar/workspace, cursor/drag control, attention/progress/badges, theme, titlebar and native appearance options. | native-ui; managed+aot | P / — | P / — | P / — | P / T | required-window, macos-negative-focus-policy, macos-native-negative-focus-policy, linux-x11-x64-focus-policy, linux-wayland-x64-focus-policy, windows-focus-policy, macos-focus-entry, macos-active-focus-policy |
| WEB-NAVIGATION | Navigate/load/error/evaluate scripts with document-start bootstrap and document-owned callbacks. | native-ui; managed+aot | I / V | I / V | I / V | I / V | windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke, linux-x11-smoke-navigation-failures, linux-wayland-smoke-navigation-failures, macos-navigation-failures |
| WEB-HISTORY-ZOOM | Reload/stop/back/forward and query navigation state; change and observe zoom. | native-ui; managed+aot | I / V | I / V | I / V | I / V | required-webview, linux-x11-smoke, linux-wayland-smoke, windows-history-zoom, linux-x11-smoke-history-zoom, linux-wayland-smoke-history-zoom, macos-history-zoom |
| WEB-DEVTOOLS | Open/close/query developer tools and apply release restrictions. | native-ui; managed+aot | P / T | I / V | I / V | P / — | required-webview, linux-x11-smoke-devtools, linux-wayland-smoke-devtools, windows-devtools-policy |
| WEB-CHILD | Create multiple child WebViews in one window with independent bounds, visibility and ingress identity. | native-ui; managed+aot | I / V | I / V | I / V | I / T | required-webview, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke, linux-x11-x64-focus-policy, linux-wayland-x64-focus-policy, windows-focus-policy, linux-x11-smoke-child-views, linux-wayland-smoke-child-views |
| WEB-REPARENT | Reparent an existing WebView atomically and update bounds, callback and destruction ownership. | native-ui; managed+aot | I / V | I / V | I / V | I / T | required-webview, windows-smoke, linux-x11-smoke, linux-wayland-smoke, macos-smoke |
| WEB-PROFILE | Select persistent/ephemeral browser contexts; retain explicit profiles and release temporary context data safely. | native-ui; managed+aot | I / V | I / V | I / V | I / — | required-webview, windows-smoke, linux-x11-smoke, linux-wayland-smoke |
| WEB-DATA | Clear selected/all browsing data and isolate configured data stores across windows. | native-ui; managed+aot | I / V | I / T | I / T | I / — | required-webview, windows-smoke, linux-x11-smoke, linux-wayland-smoke |
| WEB-ENGINE-OPTIONS | Honor adopted user agent, language, proxy, browser arguments, background, printing and platform engine creation options. | native-ui; managed+aot | P / T | P / T | P / T | P / — | required-webview, linux-x11-smoke-engine-options, linux-wayland-smoke-engine-options, windows-engine-options |
| MENU-GRAPH | Share subtrees/check state across multiple window attachments; mutation is transactional and aliases have independent lifetime. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | services, services-native, services-linux-x11-x64, services-linux-wayland-x64, bindings-macos-arm64 |
| MENU-ACCELERATOR | Dispatch shortcuts with disabled-ancestor suppression, shared membership and native focus/menu tracking. | native-ui; managed+aot | I / — | I / T | I / T | I / — | services, services-linux-x11-x64, services-linux-wayland-x64 |
| MENU-NATIVE-ROLES | Project standard native menu roles, icons, check items, popup selection and platform menu placement. | native-ui; managed+aot | P / — | P / T | P / T | P / T | required-menu, services-linux-x11-x64, services-linux-wayland-x64, services-macos-native |
| TRAY-LIFETIME | Create/update/hide/remove native tray items while the app has no window; recover shell restart and clean registrations. | native-ui; managed+aot | I / T | I / V | I / T | P / T | services, services-windows-shell, required-tray, services-linux-x11-x64, services-linux-wayland-x64, services-macos-native, linux-x11-tray-recovery |
| TRAY-INTERACTION | Deliver tray button/pointer/menu events with requested click-menu behavior and supported position/tooltip state. | native-ui; managed+aot | I / T | P / T | P / T | P / T | required-tray, services-windows-shell, services-linux-x11-x64, services-linux-wayland-x64, services-macos-native, linux-x11-tray-recovery |
| IMAGE-RGBA | Create immutable RGBA images with correct dimensions/stride/alpha and guest-resource lifetime. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-services, bindings, bindings-windows, bindings-macos-arm64, bindings-linux-x11-x64, bindings-linux-wayland-x64 |
| IMAGE-DECODE | Decode PNG/ICO image files/bytes with explicit malformed/unsupported input failure. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-services, services-native, services-linux-x11-x64, services-linux-wayland-x64, images-linux-x11-x64, images-linux-wayland-x64, images-windows-x64, images-macos-arm64 |
| PATH-DIRECTORIES | Resolve application config/data/cache/runtime/resources and OS user-directory paths consistently. | native-abi; managed+aot | I / V | I / V | I / V | I / T | required-services, services-native, services-linux-x11-x64, services-linux-wayland-x64, services-macos-native |
| DIALOG-FILES | Open single/multiple files/folders and save; apply parent, filters/default paths and distinguish cancellation. | native-ui; managed+aot | I / V | I / T | I / T | I / T | required-services, services-windows-dialogs, services-linux-x11-x64, services-linux-wayland-x64, services-macos-native |
| DIALOG-MESSAGE | Display message dialogs with title/icon/button mapping and exact accepted/cancelled result. | native-ui; managed+aot | I / V | I / T | I / T | I / T | required-services, services-windows-dialogs, services-linux-x11-x64, services-linux-wayland-x64, services-macos-native |
| DIALOG-CANCEL | Cancel queued/live dialogs and release native ownership on document/window/application shutdown. | native-ui; managed+aot | I / V | I / T | I / T | I / T | required-services, services-windows-dialogs, services-linux-x11-x64, services-linux-wayland-x64, services-macos-native |
| CLIP-TEXT | Read/write/clear UTF text with clipboard contention, ownership and cancellation semantics. | native-ui; managed+aot | I / — | I / V | I / T | I / — | services, services-native, services-linux-x11-x64, services-linux-wayland-x64 |
| CLIP-HTML | Read/write HTML fragments with valid CF_HTML/OS formats and Unicode byte offsets. | native-ui; managed+aot | I / — | I / V | I / V | I / — | services, services-native, services-linux-x11-x64, services-linux-wayland-x64, linux-x11-guest-clipboard |
| CLIP-IMAGE | Read/write images preserving RGBA alpha, stride and clipboard ownership. | native-ui; managed+aot | I / — | I / V | I / V | I / — | required-services, services-linux-x11-x64, services-linux-wayland-x64 |
| SHORTCUT-ACTIVATE | Register/remove global shortcuts and receive activation while the app is inactive; roll back partial registration. | native-ui; managed+aot | I / — | I / T | I / T | I / T | services-native, services-private-dbus-linux-x11-x64, services-private-dbus-linux-wayland-x64, services-macos-native |
| SHORTCUT-RELEASE | Receive global shortcut release events paired with the adopted activation contract. | native-ui; managed+aot | I / T | I / T | I / T | I / T | required-services, services-native, services-private-dbus-linux-x11-x64, services-private-dbus-linux-wayland-x64, services-macos-native |
| NOTIFY-SUBMIT | Request notification permission and submit with the app's own valid OS identity; propagate OS failure. | native-ui; managed+aot | I / T | I / T | I / T | I / T | required-services, services-private-dbus-linux-x11-x64, services-private-dbus-linux-wayland-x64, services-native, macos-notification-content |
| NOTIFY-DISPLAY | Observe OS notification delivery in notification center/banner with correct application identity. | native-ui; managed+aot | I / T | I / T | I / T | I / T | required-services, integration-windows, windows-installer-integration, services-native, macos-notification-content, services-private-dbus-linux-x11-x64, services-private-dbus-linux-wayland-x64 |
| VAULT-SECRETS | Create typed isolated secret records, insert/borrow/remove stored bytes, commit and reopen encrypted storage. | native-abi; managed+aot | I / V | I / V | I / V | I / V | vault, vault-windows-x64, vault-linux-x11-x64, vault-linux-wayland-x64, vault-macos-arm64 |
| VAULT-PERSIST | Reject tamper/wrong password/bounded malformed files; atomic writes, writer locking and disposed-secret lifetime. | native-abi; managed+aot | I / V | I / V | I / V | I / V | vault, vault-windows-x64, vault-linux-x11-x64, vault-linux-wayland-x64, vault-macos-arm64 |
| VAULT-PROCEDURES | Generate/recover BIP39 seeds, generate/derive SLIP10 secrets, derive Ed25519/X25519 public keys and sign Ed25519 messages without exporting private keys. | native-abi; managed+aot | I / V | I / V | I / V | I / V | vault, vault-windows-x64, vault-linux-x11-x64, vault-linux-wayland-x64, vault-macos-arm64 |
| PLUGIN-LIFECYCLE | Statically register plugin commands/services/configuration; start and reverse-stop with rollback and permission enforcement. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-FILES | Read/write/list/create/remove/rename/copy scoped files/directories, inspect metadata and use truncate/seek/open handles with binary fidelity and link boundaries. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-WATCH | Observe bounded raw filesystem change/error streams; caller controls batching, and navigation/disposal stops owned watchers. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, watch-windows-x64, watch-linux-x64, watch-macos-arm64 |
| EXT-HTTP | Perform URL-scoped HTTP requests/redirects with binary responses, streaming/cancellation and errors. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-PROCESS | Execute/spawn allowed processes and bundled sidecars; stream stdio, terminate and clean document-owned trees. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-STORE | Share persistent key/value handles with opt-in bounded-interval autosave, explicit save and failed-save recovery. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-SQL | Open SQLite, bind/query binary/numeric values, execute transactions and forward migrations with rollback/history checks. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-WEBSOCKET | Connect scoped WebSocket text/binary/close, receive events and clean document/reload state. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-TRANSFER | Upload/download files with progress, bounded memory, HTTP failures and cancellation. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-OS | Expose OS/version/architecture/locale values without fabricated platform results. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-OPENER | Open allowed URLs/files in default applications and reveal paths in a file manager. | native-ui; managed+aot | I / — | I / — | I / — | I / — | required-extensions |
| EXT-AUTOSTART | Register/query/remove OS-login startup and run the app after login. | native-ui; managed+aot | I / — | I / — | I / — | I / — | required-extensions, integration |
| EXT-INSTANCE | Enforce a single application instance and forward arguments to a running/resident primary. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-extensions, integration, integration-windows, integration-linux-x11-x64, integration-linux-wayland-x64, integration-macos-arm64 |
| EXT-DEEP-LINK | Register packaged URI schemes and route startup/runtime URL batches with owned cleanup. | native-ui; managed+aot | I / — | I / — | I / — | I / — | required-extensions, integration |
| EXT-CLI-ARGS | Parse declared launch flags, values and subcommands with validation/errors. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-LOCALHOST | Serve bundled assets through local HTTP with CSP/headers/hooks and clean shutdown. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-extensions, utilities-windows, utilities-macos-arm64, utilities-linux-x64 |
| EXT-LOG | Write frontend/backend logs to configured bounded/rotated outputs with concurrent UTF records. | managed-runtime; managed+aot | I / V | I / V | I / V | I / V | required-extensions, extensions, extensions-windows, extensions-linux-x11-x64, extensions-linux-wayland-x64, extensions-macos-arm64 |
| EXT-PERSISTED-SCOPE | Persist selected file/directory candidates and restore them only after fresh exact host approval, expiry/type/link validation and revocation checks. | native-abi; managed+aot | I / V | I / V | I / V | I / V | required-extensions, utilities-windows, utilities-macos-arm64, utilities-linux-x64 |
| EXT-POSITIONER | Position windows relative to screen/tray anchors with monitor bounds. | native-ui; managed+aot | I / T | I / — | U / — | I / — | required-extensions, utilities-windows |
| EXT-WINDOW-STATE | Persist and restore normal/minimized/maximized/fullscreen bounds and flags across processes. | native-ui; managed+aot | I / V | I / — | I / — | I / — | required-extensions, utilities-windows, windows-window-state-persistence |
| GEN-ENDPOINT | Generate static endpoint registration/serializers from typed C# methods with useful unsupported-shape diagnostics. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | generators, generator-consumer, generator-linux-consumer, generator-linux-framework-oracle, generator-linux-diagnostics, generator-typescript, generator-framework-typescript, generator-macos-consumer, generator-macos-framework-oracle, generator-macos-diagnostics |
| GEN-TYPESCRIPT | Generate JS/TS endpoint/DTO bindings for supported JSON names, enums, nullability, generics and polymorphic mappings. | build-tooling; managed+aot | P / T | P / — | P / — | P / — | generators, generator-consumer, generator-framework-oracle, generator-framework-typescript, generator-typescript |
| TS-PACKAGE | Consume a packed independent TypeScript SDK with type/runtime validation, async bridge readiness and cancellation. | managed-runtime; packed-node | I / V | I / — | I / — | I / — | desktop-api, closure |
| TS-DESKTOP | Use authorized frontend core and adopted extension APIs with typed data, target scoping and document-owned event/resource cleanup. | native-ui; managed+aot | I / T | I / T | I / — | I / T | required-frontend, bindings, bindings-windows, windows-smoke, linux-x11-guest-clipboard, bindings-macos-arm64, linux-x11-x64-focus-policy, linux-wayland-x64-focus-policy, windows-focus-policy |
| BLAZOR-MANAGED | Render Razor components, events, navigation, JS/.NET interop and document/disposal through the real WebView. | native-ui; managed | I / V | I / V | I / V | I / V | required-blazor, blazor, blazor-windows-ui, blazor-linux-x11-x64-ui, blazor-linux-wayland-x64-ui, blazor-macos-arm64-ui |
| BLAZOR-AOT | Run opted-in NativeAOT Razor rendering, registered callbacks and interop through the native WebView. | native-ui; managed+aot | R / B | R / B | R / B | R / B | required-blazor, blazor |
| CLI-CREATE | Create new apps and initialize existing app integration with usable framework/package references. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | toolchain, windows-package-consumer, macos-package-consumer, linux-package-components |
| CLI-DEV | Run frontend hooks/dev-server readiness, managed/AOT app watching/restart and child-tree cleanup. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | toolchain, windows-package-consumer, linux-package-components, macos-cli-headless-consumers, macos-cli-dev-watchers |
| CLI-PUBLISH | Publish managed self-contained/framework-dependent and NativeAOT apps per supported RID with working assets. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | toolchain, toolchain-publish, windows-package-consumer, toolchain-macos-source, macos-package-consumer, linux-package-components |
| CLI-CONFIG | Load/validate owned configuration, platform overrides and meaningful malformed/ambiguous-input errors. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | toolchain, windows-package-consumer, macos-package-consumer, linux-package-components |
| BUILD-ASSETS | Run frontend build hooks and deterministically embed/stage assets with stale cleanup and content identity. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | toolchain, toolchain-publish, windows-package-consumer, toolchain-macos-source, macos-package-consumer, linux-package-components |
| BUILD-RESOURCES | Stage configured resources and external sidecars into published/installed apps with preserved paths. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | required-toolchain, toolchain-publish, windows-package-consumer, toolchain-macos-source, macos-package-consumer, linux-package-components |
| BUILD-METADATA | Generate Windows icon/version/DPI/manifest and bundle metadata from validated app settings. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | required-toolchain, toolchain-publish, windows-package-consumer, toolchain-macos-source, macos-package-consumer, linux-package-components, linux-package-metadata, macos-package-metadata |
| BUILD-CONSUMER | Restore/build/publish/launch a package-only consumer without Rust/Cargo or maintainer-only compilers. | native-ui; managed+aot | I / V | I / V | I / T | I / V | closure, toolchain, windows-package-consumer, toolchain-macos-source, macos-package-consumer, linux-x11-package-consumer, linux-package-components |
| BUILD-BINDINGS | Export generated frontend bindings automatically through MSBuild and a command without running user application code. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | generators, toolchain-bindings, windows-package-consumer, toolchain-macos-source, macos-package-consumer, linux-package-components |
| CLI-ICON | Generate application icon resources from source images. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | required-toolchain, windows-cli-utility-consumers, linux-cli-utility-consumers, macos-cli-utility-consumers |
| CLI-SIGNER | Configure and validate supported Windows signing commands and macOS signing identity/entitlements before packaging, with explicit no-sign control. | build-tooling; managed+aot | I / — | I / — | I / — | I / — | required-toolchain |
| CLI-COMPLETIONS | Generate usable shell completions for supported CLI commands. | build-tooling; managed+aot | I / T | I / T | I / T | I / T | required-toolchain, windows-cli-utility-consumers, linux-cli-utility-consumers, macos-cli-utility-consumers |
| CLI-ACL | Author/inspect permission and capability configuration with validation. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | required-toolchain, permissions-consumer, windows-package-consumer, linux-package-components, macos-cli-headless-consumers |
| CLI-PLUGIN | Scaffold/install/remove a static .NET plugin and its build registration. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | required-toolchain, toolchain, windows-package-consumer, linux-package-components, macos-cli-headless-consumers |
| CLI-INFO | Provide the adopted explicit CLI diagnostic output without automatic retained environment reports. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | required-toolchain, windows-cli-utility-consumers, linux-cli-utility-consumers, macos-cli-utility-consumers |
| PACKAGE-WINDOWS | Generate MSI and NSIS artifacts containing runnable app, resources, icons and correct shortcut/association metadata. | build-tooling; managed+aot | I / V | — | — | — | required-packaging, windows-installer-integration, windows-package-consumer |
| PACKAGE-LINUX | Generate deb/rpm/AppImage artifacts with runnable app, desktop entry, dependencies, resources and icons. | build-tooling; managed+aot | — | I / V | I / V | — | required-packaging, linux-package-components, linux-package-metadata, linux-source-package-parity |
| PACKAGE-MACOS | Generate app/DMG artifacts with bundle identity, icons, URI declarations and supported existing signing. | build-tooling; managed+aot | — | — | — | I / V | required-packaging, macos-production-app, toolchain-macos-source, macos-package-consumer, macos-package-metadata |
| PACKAGE-SIGNING | Execute existing supported Windows/macOS signing paths and reject failed signing before reporting success. | build-tooling; managed+aot | I / — | — | — | I / — | required-packaging |
| PACKAGE-LIFECYCLE | Install, launch, upgrade and uninstall each adopted artifact, preserving user data and removing owned integration only. | native-ui; managed+aot | P / T | P / T | P / T | P / T | required-packaging, windows-installer-integration, windows-package-consumer, linux-x11-package-consumer, linux-package-components, macos-package-consumer, windows-installer-upgrade-recovery, linux-x11-source-upgrade-recovery |
| PRODUCT-CUTOVER | Use the independent path by default; production restore/build/release/frontend/publish graphs have no Rust/Tauri fallback. | build-tooling; managed+aot | I / V | I / V | I / V | I / V | closure, windows-package-consumer, macos-package-consumer, linux-package-components |

## Missing behavior and acceptance

These source gaps remain after the documented redesigns. IDs may be complete on another target; use the per-OS table above. `--missing` prints a sorted behavior/target/gap list; `--json` includes source references for unfinished implementation and a separate list of pending execution acceptance. No planned gate counts as a successful check.

| Component | Partially implemented on at least one target | Missing | Unsupported / retired |
| --- | --- | --- | --- |
| window | WIN-EFFECTS, WIN-FLAGS, WIN-FOCUS-INPUT, WIN-PLATFORM-OPTIONS | — | WIN-POSITION |
| webview | WEB-DEVTOOLS, WEB-ENGINE-OPTIONS | — | — |
| menu | MENU-NATIVE-ROLES | — | — |
| tray | TRAY-INTERACTION, TRAY-LIFETIME | — | — |
| extensions | — | — | EXT-POSITIONER |
| frontend | GEN-TYPESCRIPT | — | — |
| blazor | — | — | BLAZOR-AOT |
| packaging | PACKAGE-LIFECYCLE | — | — |

Explicit unsupported/retired cases retain zero credit:

- **WIN-POSITION**: Move/center windows relative to actual monitor/work-area coordinates, including negative coordinates. Native Win32/GTK-X11/AppKit move/center implementations exist; native Wayland global positioning is unsupported and remains uncredited. Positive native position checks do not prove negative-coordinate execution; that expanded native acceptance remains pending without changing user display settings.
- **EXT-POSITIONER**: Position windows relative to screen/tray anchors with monitor bounds. DPI/work-area/tray anchor calculations and MoveAsync are implemented. Tray anchors require a platform-provided rectangle. Native Wayland global positioning is unsupported and remains uncredited; native move acceptance is pending.
- **BLAZOR-AOT**: Run opted-in NativeAOT Razor rendering, registered callbacks and interop through the native WebView. Explicitly retired: the independent host uses the official managed Blazor renderer; that framework does not support NativeAOT. The old experimental AOT behavior remains in this denominator, with zero credit and no runtime fallback.

## Executable checks

| Gate | Kind / target | Command |
| --- | --- | --- |
| core | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Tests -c Release` |
| assets | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Assets.Tests -c Release` |
| services | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Services.Tests -c Release` |
| services-native | native; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Services.Tests -c Release -- --native` |
| vault | native-library; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Security.Vault.Tests -c Release` |
| toolchain | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release` |
| generators | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet test tests/NetWiv.Desktop.Generators.Tests -c Release` |
| desktop-api | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `node tests/desktop-api/run.mjs` |
| closure | static; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `node tests/desktop-api/dependency-closure.mjs` |
| windows-smoke | native; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Windows.Smoke -c Release` |
| linux-x11-smoke | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `artifacts/desktop-coverage/linux-x11-x64-managed/NetWiv.Desktop.Linux.Smoke` |
| linux-wayland-smoke | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/linux-wayland-x64-managed/NetWiv.Desktop.Linux.Smoke` |
| macos-smoke | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke` |
| extensions | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release` |
| integration | native-library; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Integration.Tests -c Release` |
| bindings | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Bindings.Tests -c Release` |
| blazor | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Blazor.Tests -c Release` |
| generator-consumer | managed; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Generators.Consumer -c Release` |
| extensions-windows | native-library; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release` |
| integration-windows | native-library; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Integration.Tests -c Release` |
| bindings-windows | managed; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Bindings.Tests -c Release` |
| vault-windows-x64 | native-library; windows-x64 | `dotnet run --project tests/NetWiv.Security.Vault.Tests -c Release` |
| vault-linux-x11-x64 | native-library; linux-x11-x64 | `dotnet run --project tests/NetWiv.Security.Vault.Tests -c Release` |
| vault-linux-wayland-x64 | native-library; linux-wayland-x64 | `dotnet run --project tests/NetWiv.Security.Vault.Tests -c Release` |
| blazor-windows-ui | native; windows-x64 | `dotnet run --project samples/NetWiv.Desktop.BlazorApp -c Release -- --smoke` |
| integration-linux-x11-x64 | native-library; linux-x11-x64 | `dotnet run --project tests/NetWiv.Desktop.Integration.Tests -c Release` |
| integration-linux-wayland-x64 | native-library; linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Integration.Tests -c Release` |
| services-windows-dialogs | native; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Services.Tests -c Release -- --dialogs` |
| services-windows-shell | native; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Services.Tests -c Release -- --native --shell` |
| assets-windows | managed; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Assets.Tests -c Release` |
| policy-managed | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Tests -c Release` |
| utilities-windows | managed; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Utilities.Tests -c Release` |
| core-windows | managed; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Tests -c Release` |
| protocol-windows | managed; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Protocol.Tests -c Release` |
| extensions-linux-x11-x64 | native-library; linux-x11-x64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release` |
| extensions-linux-wayland-x64 | native-library; linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release` |
| toolchain-publish | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --metadata-fixture` |
| toolchain-bindings | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --aot-consumer --metadata-fixture` |
| permissions-consumer | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --permissions-consumer --aot-consumer` |
| protocol-linux-x11-x64 | managed; linux-x11-x64 | `dotnet run --project tests/NetWiv.Desktop.Protocol.Tests -c Release` |
| protocol-linux-wayland-x64 | managed; linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Protocol.Tests -c Release` |
| core-linux-x11-x64 | managed; linux-x11-x64 | `dotnet run --project tests/NetWiv.Desktop.Tests -c Release` |
| core-linux-wayland-x64 | managed; linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Tests -c Release` |
| services-linux-x11-x64 | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","NETWIV_TEST_OWNED_X11":"1"}` `dotnet run --project tests/NetWiv.Desktop.Linux.Services.Tests -c Release` |
| services-linux-wayland-x64 | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `dotnet run --project tests/NetWiv.Desktop.Linux.Services.Tests -c Release` |
| windows-installer-integration | managed; windows-x64 | `dotnet run --project tests/NetWiv.Toolchain.Windows.Integration.Tests -c Release -- --nsis-lifecycle --msi-lifecycle` |
| services-private-dbus-linux-x11-x64 | native-library; linux-x11-x64 | `{"GDK_BACKEND":"x11","NETWIV_TEST_PRIVATE_DBUS_CHILD":"1"}` `dotnet run --project tests/NetWiv.Desktop.Linux.Services.Tests -c Release` |
| services-private-dbus-linux-wayland-x64 | native-library; linux-wayland-x64 | `{"GDK_BACKEND":"wayland","NETWIV_TEST_PRIVATE_DBUS_CHILD":"1"}` `dotnet run --project tests/NetWiv.Desktop.Linux.Services.Tests -c Release` |
| linux-x11-guest-clipboard | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","NETWIV_TEST_OWNED_X11":"1"}` `dotnet run --project tests/NetWiv.Desktop.Linux.Services.Tests -c Release -- --synthetic-guest-clipboard` |
| windows-package-consumer | native; windows-x64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -p:NetWivTestFramework=net10.0 -- --package-feed artifacts/desktop-feed --package-version 0.1.0-dev --publish --aot-consumer --metadata-fixture --desktop-packages --msi-lifecycle --workflow-consumer --dev-aot --permissions-consumer --plugin-consumer --dotnet10-only --installed-init-consumer` |
| core-macos-arm64 | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Tests -c Release` |
| protocol-macos-arm64 | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Protocol.Tests -c Release` |
| bindings-macos-arm64 | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Bindings.Tests -c Release` |
| integration-macos-arm64 | native-library; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Integration.Tests -c Release` |
| macos-production-app | native; macos-arm64 | `dotnet run --project src/NetWiv.Toolchain -c Release -- bundle --directory artifacts/desktop-coverage/mac-fixture --publish-directory artifacts/desktop-coverage/mac-payload --rid osx-arm64 --formats app --output artifacts/desktop-coverage/mac-bundle --no-sign` |
| services-macos-native | native; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.MacOS.Services.Tests -c Release -- --native` |
| macos-notification-content | native-library; macos-arm64 | `sh tests/NetWiv.Desktop.MacOS.Services.Tests/run-native-notification-tests.sh` |
| toolchain-macos-source | native; macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --consumer --publish --aot-consumer --desktop-packages --metadata-fixture` |
| vault-macos-arm64 | native-library; macos-arm64 | `dotnet run --project tests/NetWiv.Security.Vault.Tests -c Release` |
| macos-package-consumer | native; macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --package-feed artifacts/desktop-feed --package-version 0.1.0-dev --consumer --publish --aot-consumer --desktop-packages --metadata-fixture --installed-init-consumer` |
| linux-package-components | managed; linux-x11-x64, linux-wayland-x64 | `bash scripts/run-desktop-x11.sh dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -p:NetWivTestFramework=net10.0 -- --package-feed artifacts/desktop-feed --package-version 0.1.0-dev --permissions-consumer --plugin-consumer --plugin-install-consumer --workflow-consumer --dev-aot --publish --aot-consumer --desktop-packages --metadata-fixture --installed-init-consumer --linux-packages --appimage-runtime artifacts/appimage-runtime --dotnet10-only` |
| linux-x11-package-consumer | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `bash scripts/run-desktop-x11.sh dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -p:NetWivTestFramework=net10.0 -- --package-feed artifacts/desktop-feed --package-version 0.1.0-dev --permissions-consumer --plugin-consumer --plugin-install-consumer --workflow-consumer --dev-aot --publish --aot-consumer --desktop-packages --metadata-fixture --installed-init-consumer --linux-packages --appimage-runtime artifacts/appimage-runtime --dotnet10-only` |
| bindings-linux-x11-x64 | managed; linux-x11-x64 | `dotnet run --project tests/NetWiv.Desktop.Bindings.Tests -c Release` |
| bindings-linux-wayland-x64 | managed; linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Bindings.Tests -c Release` |
| generator-framework-oracle | managed; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Generators.Numeric.Consumer -c Release` |
| generator-framework-typescript | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `node tests/NetWiv.Desktop.Generators.Numeric.Consumer/verify-typescript.mjs` |
| generator-typescript | managed; windows-x64, linux-x11-x64, linux-wayland-x64, macos-arm64 | `node tests/NetWiv.Desktop.Generators.Consumer/verify-typescript.mjs` |
| windows-installer-upgrade-recovery | native; windows-x64 | `dotnet run --project tests/NetWiv.Toolchain.Windows.Integration.Tests -c Release -- --upgrade-recovery` |
| macos-negative-focus-policy | native; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.MacOS.Smoke -c Release -- --focus-policy` |
| macos-native-negative-focus-policy | native-library; macos-arm64 | `sh tests/NetWiv.Desktop.MacOS.Smoke/run-native-focus-tests.sh` |
| linux-x11-x64-focus-policy | native; linux-x11-x64 | `{"GDK_BACKEND":"x11"}` `bash scripts/run-desktop-x11.sh dotnet run --project tests/NetWiv.Desktop.Linux.Smoke -c Release -- --synthetic-focus-policy` |
| linux-wayland-x64-focus-policy | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `dotnet run --project tests/NetWiv.Desktop.Linux.Smoke -c Release -- --synthetic-focus-policy` |
| windows-focus-policy | native; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Windows.Smoke -c Release -- --focus-policy` |
| linux-package-metadata | managed; linux-x11-x64, linux-wayland-x64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --linux-metadata-only --appimage-runtime artifacts/appimage-runtime` |
| macos-package-metadata | native; macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --package-feed artifacts/desktop-feed --package-version 0.1.0-replacement.8 --desktop-packages` |
| linux-source-package-parity | managed; linux-x11-x64, linux-wayland-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `bash scripts/run-desktop-x11.sh dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --consumer --desktop-packages --linux-packages --appimage-runtime artifacts/appimage-runtime` |
| windows-published-restart | native; windows-x64 | `artifacts/desktop-coverage/windows-restart-managed/NetWiv.Desktop.Windows.Smoke.exe --restart-check` |
| extensions-macos-arm64 | native-library; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release` |
| assets-macos-arm64 | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Assets.Tests -c Release` |
| utilities-macos-arm64 | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Utilities.Tests -c Release` |
| windows-history-zoom | native; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Windows.Smoke -c Release -- --history-zoom` |
| windows-cli-utility-consumers | managed; windows-x64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -- --cli-utilities-only --aot-consumer` |
| assets-linux-x64 | managed; linux-x11-x64, linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Assets.Tests -c Release -p:NetWivTestFramework=net10.0` |
| utilities-linux-x64 | managed; linux-x11-x64, linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Utilities.Tests -c Release -p:NetWivTestFramework=net10.0` |
| linux-x11-smoke-engine-options | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `artifacts/desktop-coverage/linux-x11-x64-managed/NetWiv.Desktop.Linux.Smoke --engine-options` |
| linux-wayland-smoke-engine-options | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/linux-wayland-x64-managed/NetWiv.Desktop.Linux.Smoke --engine-options` |
| watch-windows-x64 | native-library; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release` |
| watch-linux-x64 | native-library; linux-x11-x64, linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release -p:NetWivTestFramework=net10.0` |
| watch-macos-arm64 | native-library; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Extensions.Tests -c Release` |
| linux-x11-smoke-history-zoom | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `artifacts/desktop-coverage/linux-x11-x64-managed/NetWiv.Desktop.Linux.Smoke --history-zoom` |
| linux-wayland-smoke-history-zoom | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/linux-wayland-x64-managed/NetWiv.Desktop.Linux.Smoke --history-zoom` |
| linux-cli-utility-consumers | managed; linux-x11-x64, linux-wayland-x64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -p:NetWivTestFramework=net10.0 -- --cli-utilities-only --aot-consumer --bash /bin/bash --zsh <owned-zsh> --fish <owned-fish> --elvish <owned-elvish>` |
| blazor-linux-x11-x64-ui | native; linux-x11-x64 | `{"GDK_BACKEND":"x11"}` `artifacts/desktop-coverage/blazor-linux-x11-x64/NetWiv.Desktop.BlazorApp --smoke` |
| blazor-linux-wayland-x64-ui | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/blazor-linux-wayland-x64/NetWiv.Desktop.BlazorApp --smoke` |
| macos-ipc-checks | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --ipc-checks` |
| macos-published-restart | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --restart` |
| blazor-macos-arm64-ui | native; macos-arm64 | `artifacts/desktop-coverage/blazor-macos-arm64/NetWiv.Desktop.BlazorApp --smoke` |
| generator-linux-consumer | managed; linux-x11-x64, linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Generators.Consumer -c Release` |
| generator-linux-framework-oracle | managed; linux-x11-x64, linux-wayland-x64 | `dotnet run --project tests/NetWiv.Desktop.Generators.Numeric.Consumer -c Release` |
| generator-linux-diagnostics | managed; linux-x11-x64, linux-wayland-x64 | `dotnet test tests/NetWiv.Desktop.Generators.Tests -c Release -- RunConfiguration.DotNetHostPath=<matching-dotnet-host>` |
| macos-close-policy | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --close-policy` |
| linux-x11-smoke-file-assets | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `artifacts/desktop-coverage/linux-x11-x64-managed/NetWiv.Desktop.Linux.Smoke --file-assets` |
| linux-wayland-smoke-file-assets | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/linux-wayland-x64-managed/NetWiv.Desktop.Linux.Smoke --file-assets` |
| macos-request-policy | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --request-policy` |
| macos-file-assets | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --file-assets` |
| linux-x11-tray-recovery | native; linux-x11-x64 | `bash scripts/run-linux-services-interaction.sh timeout 90s artifacts/desktop-coverage/services-tray-managed/NetWiv.Desktop.Linux.Services.Tests --watcher-recovery --tray-only` |
| macos-cli-utility-consumers | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -p:NetWivTestFramework=net10.0 -- --cli-utilities-only --aot-consumer --bash /bin/bash --zsh /bin/zsh` |
| macos-cli-headless-consumers | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -p:NetWivTestFramework=net10.0 -- --headless-consumers-only --permissions-consumer --plugin-install-consumer --dev-managed --aot-consumer` |
| macos-cli-dev-watchers | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -p:NetWivTestFramework=net10.0 -- --headless-consumers-only --dev-aot` |
| generator-macos-consumer | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Generators.Consumer -c Release` |
| generator-macos-framework-oracle | managed; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.Generators.Numeric.Consumer -c Release` |
| generator-macos-diagnostics | managed; macos-arm64 | `dotnet test tests/NetWiv.Desktop.Generators.Tests -c Release -- RunConfiguration.DotNetHostPath=<matching-dotnet-host>` |
| macos-binary-replies | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --binary-replies` |
| linux-x11-source-upgrade-recovery | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `bash scripts/run-desktop-x11.sh dotnet run --project tests/NetWiv.Toolchain.Tests -c Release -p:NetWivTestFramework=net10.0 -- --consumer --desktop-packages --linux-packages --linux-upgrade-recovery --appimage-runtime artifacts/appimage-runtime` |
| macos-history-zoom | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --history-zoom` |
| macos-focus-entry | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --focus-entry` |
| macos-active-focus-policy | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --focus-policy --active-focus` |
| linux-x11-smoke-navigation-failures | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `artifacts/desktop-coverage/linux-x11-x64-managed/NetWiv.Desktop.Linux.Smoke --navigation-failures` |
| linux-wayland-smoke-navigation-failures | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/linux-wayland-x64-managed/NetWiv.Desktop.Linux.Smoke --navigation-failures` |
| linux-x11-smoke-child-views | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `artifacts/desktop-coverage/linux-x11-x64-managed/NetWiv.Desktop.Linux.Smoke --child-views` |
| linux-wayland-smoke-child-views | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/linux-wayland-x64-managed/NetWiv.Desktop.Linux.Smoke --child-views` |
| windows-engine-options | native; windows-x64 | `artifacts/desktop-coverage/windows-engine-options-managed/NetWiv.Desktop.Windows.Smoke.exe --engine-options` |
| windows-window-state-persistence | native; windows-x64 | `artifacts/desktop-coverage/windows-window-state-persistence-managed/NetWiv.Desktop.Windows.Smoke.exe --window-state-persistence` |
| images-linux-x11-x64 | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","NETWIV_TEST_OWNED_X11":"1"}` `dotnet run --project tests/NetWiv.Desktop.Linux.Services.Tests -c Release -- --images` |
| images-linux-wayland-x64 | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `dotnet run --project tests/NetWiv.Desktop.Linux.Services.Tests -c Release -- --images` |
| linux-x11-smoke-devtools | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `artifacts/desktop-coverage/linux-x11-x64-managed/NetWiv.Desktop.Linux.Smoke --devtools` |
| linux-wayland-smoke-devtools | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/linux-wayland-x64-managed/NetWiv.Desktop.Linux.Smoke --devtools` |
| windows-devtools-policy | native; windows-x64 | `artifacts/desktop-coverage/windows-devtools-policy-managed/NetWiv.Desktop.Windows.Smoke.exe --devtools-policy` |
| images-windows-x64 | native; windows-x64 | `dotnet run --project tests/NetWiv.Desktop.Services.Tests -c Release -- --images` |
| images-macos-arm64 | native; macos-arm64 | `dotnet run --project tests/NetWiv.Desktop.MacOS.Services.Tests -c Release -- --images` |
| macos-navigation-failures | native; macos-arm64 | `artifacts/desktop-coverage/macos-arm64-managed/NetWiv.Desktop.MacOS.Smoke --navigation-failures` |
| linux-x11-smoke-app-visibility | native; linux-x11-x64 | `{"GDK_BACKEND":"x11","GDK_SCALE":"2"}` `artifacts/desktop-coverage/linux-x11-x64-managed/NetWiv.Desktop.Linux.Smoke --app-visibility` |
| linux-wayland-smoke-app-visibility | native; linux-wayland-x64 | `{"GDK_BACKEND":"wayland"}` `artifacts/desktop-coverage/linux-wayland-x64-managed/NetWiv.Desktop.Linux.Smoke --app-visibility` |

AOT gates require `aot.publish` followed by `aot.execute` on the same target OS/backend, or an explicit `aot.publishAndExecute` consumer runner that asserts both operations. Available commands do not imply they were run. `required-*` gates deliberately identify missing executable coverage; their requirement source is design document 09. Inventory validation never executes a desktop program or upgrades a verification status.

To update an assessment, trace the complete callable behavior and platform implementation before changing I/P/M/U/R. Upgrade V only after the named gate’s relevant assertions and every required mode execute on that target. Record the narrow observation in `validationScope`; do not add timestamps, machine inventories, retained logs or per-run reports. Intentional retirement requires a reason and remains uncredited in the fixed denominator.
