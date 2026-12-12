# macOS benchmark adapters

The replacement and baseline projects use the unchanged shared workload. Both
require macOS 14 or later and a real application bundle with identifier
`org.netwiv.benchmark`. Publish managed and NativeAOT lanes separately and bundle
each executable before passing its `Contents/MacOS` path to the benchmark runner.

The exact profile-attested main window receives one public
`activateIgnoringOtherApps:YES` request before startup completes, identically in
both adapters. This benchmark-only startup preparation does not establish that
the production backend's initial-focus behavior is correct. Before the first
measurement, both adapters require
that window to be active, key and unoccluded and its initial document to be
visible. An unavailable foreground session fails explicitly. The launch-to-ready
startup interval includes this preparation; echo, binary and allocation stages
start afterward. This adds no heartbeat or throttling override and does not
change the later intentional hidden-window and windowless stages. Other
platform adapters do not install the optional preflight hooks.

`--test-preflight` checks the absent-hook behavior without loading AppKit.
`node preflight.test.mjs` checks the shared macOS adapter suffix, including the
hidden shutdown document exemption. Neither test establishes foreground GUI
acceptance.

Build `build.sh` on macOS before publishing either project. Consumers of framework
packages do not build this benchmark-only interop library.

Each runner profile GUID maps to the same application-scoped, named persistent
WK website data store in both implementations. The adapters verify the actual
main WKWebView store identifier before accepting startup. A fresh identifier is
shared across the main, lifecycle and final hidden windows of one process.
After that process exits, the runner invokes `--cleanup-profile <GUID>` on the
same bundle executable. Only the exact derived identifier is removed; completion
or timeout determines whether the run is valid. Store cleanup is outside timed
shutdown.
The cold cleanup process initializes WebKit through an unloaded ephemeral view
before calling its public asynchronous store-removal API. This avoids using the
default store and is identical for both adapters, outside all measured phases.

The engine string identifies the loaded WebKit framework version and build.
Parent memory is Mach `TASK_VM_INFO.phys_footprint`, labelled
`physical_footprint_bytes`; it is not a private committed/resident byte counter.
Compare these metrics only within macOS. Browser processes remain outside the
parent counters, and GC allocation counts exclude native allocations.
