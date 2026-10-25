# Desktop performance comparison

These executable fixtures compare the owned .NET Windows/WebView2,
Linux/GTK3/WebKitGTK and macOS/WKWebView paths with the
original Rust adapter at `c9ca2455b9cfec19b28ff59af99cf56cf23f2cfa`. The baseline is
a research fixture outside the production solution and package graph. Its source
must come from that revision; an arbitrary installed package is not equivalent.
The platform adapters link the same application, JavaScript workload and counters.
They use real native engines. macOS fixtures require matching app bundles,
named-profile selection, foreground readiness and cleanup checks on the native
host before measurements.

The runner prints measurements to the console and does not retain reports or
inventories. Run it in a quiet desktop session after other builds and native
smokes finish. Do not compare managed and AOT modes against each other. Both
executables must run on the same OS and installed engine. The runner rejects
different exact engine versions, deployment modes or .NET runtime versions.
Windows queries the official WebView2 loader; Linux queries the native
`webkit_get_*_version` functions. macOS queries the WebKit framework bundle that
owns `WKWebView`. No reduced user-agent version is used.

## Prepare the baseline

From the repository root in PowerShell, extract an isolated snapshot. This does
not change the working tree or the user's original checkout.

```powershell
New-Item -ItemType Directory artifacts -Force | Out-Null
git archive --format=zip --output=artifacts/benchmark-baseline.zip c9ca2455b9cfec19b28ff59af99cf56cf23f2cfa
Expand-Archive artifacts/benchmark-baseline.zip artifacts/benchmark-baseline -Force
Push-Location artifacts/benchmark-baseline
pwsh -File scripts/build-native.ps1 -Configuration Release
Pop-Location
```

Building this historical fixture
requires its pinned Cargo toolchain and native compiler. The replacement consumer
does not use them. `BaselineSource` can select another extraction location of the
same revision without modifying the project file.

## Build and run

Build `packages/desktop-api` first with its ordinary npm build command so the
replacement fixture embeds the current SDK JavaScript modules.

```powershell
dotnet run --project benchmarks/NetWiv.Desktop.Benchmarks.Runner -c Release -- --self-test
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks.Baseline -c Release -r win-x64 --self-contained true -o artifacts/benchmarks/baseline-managed
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks -c Release -r win-x64 --self-contained true -o artifacts/benchmarks/replacement-managed
dotnet run --project benchmarks/NetWiv.Desktop.Benchmarks.Runner -c Release -- --validate artifacts/benchmarks/baseline-managed/NetWiv.Desktop.Benchmarks.Baseline.exe artifacts/benchmarks/replacement-managed/NetWiv.Desktop.Benchmarks.exe
dotnet run --project benchmarks/NetWiv.Desktop.Benchmarks.Runner -c Release -- artifacts/benchmarks/baseline-managed/NetWiv.Desktop.Benchmarks.Baseline.exe artifacts/benchmarks/replacement-managed/NetWiv.Desktop.Benchmarks.exe 5
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks.Baseline -c Release -r win-x64 --self-contained true -p:PublishAot=true -o artifacts/benchmarks/baseline-aot
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks -c Release -r win-x64 --self-contained true -p:PublishAot=true -o artifacts/benchmarks/replacement-aot
dotnet run --project benchmarks/NetWiv.Desktop.Benchmarks.Runner -c Release -- artifacts/benchmarks/baseline-aot/NetWiv.Desktop.Benchmarks.Baseline.exe artifacts/benchmarks/replacement-aot/NetWiv.Desktop.Benchmarks.exe 5
```

The comparison discards one complete process trial per adapter, alternates trial
order, then prints median and range across at least five trials. Per-trial output
uses round-trip-precision console values; summary tables use three decimal places.
A numerical tolerance of `1e-6` in the metric's unit handles floating-point
representation at an inclusive regression boundary; for latency this is one
nanosecond, not a relaxation of its one-millisecond material floor.
Each process gets
a new explicit temporary profile, shared by its lifecycle windows. The runner
cleans only its owned profile after exit. OS filesystem/engine caches are warm;
this is **fresh-profile warm-cache startup**, not an uncached cold boot.
`--validate` executes the complete pair once and discards timings, for checking
the fixture before the quiet measurement window.
Prefix the executable pair with `--diagnose` and select two trials when
investigating a repeated severe regression. This prints the same metrics but
does not replace the final comparison with at least five measured trials.

## Linux

Use an isolated Linux checkout with .NET SDK, the NativeAOT compiler prerequisites,
GTK3/WebKitGTK 4.1 and their development dependencies. The historical Rust fixture
also needs its pinned Cargo toolchain, GTK3/WebKitGTK/libsoup 3 headers and
libappindicator development files. Keep baseline source and toolchains outside
the production dependency graph; do not substitute a different native library.

```sh
mkdir -p artifacts/benchmark-baseline
git archive c9ca2455b9cfec19b28ff59af99cf56cf23f2cfa | tar -x -C artifacts/benchmark-baseline
(cd artifacts/benchmark-baseline && bash scripts/build-native.sh)
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks.Runner -c Release -r linux-x64 --self-contained true -o artifacts/benchmarks/runner
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks.Baseline.Linux -c Release -r linux-x64 --self-contained true -o artifacts/benchmarks/baseline-managed
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks.Linux -c Release -r linux-x64 --self-contained true -o artifacts/benchmarks/replacement-managed
xvfb-run -a dbus-run-session env GDK_BACKEND=x11 artifacts/benchmarks/runner/NetWiv.Desktop.Benchmarks.Runner artifacts/benchmarks/baseline-managed/NetWiv.Desktop.Benchmarks.Baseline.Linux artifacts/benchmarks/replacement-managed/NetWiv.Desktop.Benchmarks.Linux 5
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks.Baseline.Linux -c Release -r linux-x64 --self-contained true -p:PublishAot=true -o artifacts/benchmarks/baseline-aot
dotnet publish benchmarks/NetWiv.Desktop.Benchmarks.Linux -c Release -r linux-x64 --self-contained true -p:PublishAot=true -o artifacts/benchmarks/replacement-aot
xvfb-run -a dbus-run-session env GDK_BACKEND=x11 artifacts/benchmarks/runner/NetWiv.Desktop.Benchmarks.Runner artifacts/benchmarks/baseline-aot/NetWiv.Desktop.Benchmarks.Baseline.Linux artifacts/benchmarks/replacement-aot/NetWiv.Desktop.Benchmarks.Linux 5
```

These commands use a private virtual X11 display with real GTK/WebKit processes.
Label WSL/Xvfb results as virtual/headless execution; they do not establish physical
Linux or native Wayland performance. Both adapters must use the same display
backend and engine settings. Do not compare Linux results against Windows values
as a replacement regression test. No macOS values are inferred from either OS.
Each Linux fixture verifies the actual `GdkX11Display`/`GdkWaylandDisplay` against
`GDK_BACKEND`, and the runner rejects a backend mismatch between adapters. A
Wayland environment variable alone is not treated as proof of native Wayland.
For a native Wayland session, replace the `xvfb-run` prefix with that session's
`dbus-run-session env GDK_BACKEND=wayland` and the appropriate compositor socket
environment; run the same managed/AOT executable pairs and workload unchanged.

## macOS profile and launch requirements

Both adapters must run their real Mach-O executables directly from separate
`.app/Contents/MacOS` bundles with the same `org.netwiv.benchmark` bundle identity.
A shell wrapper or `dotnet` DLL launch does not establish that identity. The
native adapter must attest the actual main bundle identifier before measurement.
Managed self-contained and NativeAOT builds are separate comparisons.

On a system supporting named `WKWebsiteDataStore` profiles, each process receives
the runner's fresh N-format GUID as its profile identity. Both adapters derive
the same store UUID from the first 16 bytes of SHA-256 over UTF-8
`org.netwiv.benchmark`, a NUL, and that profile identity, interpreted as a .NET
`Guid`. The legacy adapter passes its big-endian UUID bytes explicitly through
`DataStoreIdentifier`; a data-directory setting alone does not select this store.
The replacement uses the same named persistent context. Both verify the actual
main WebView's store identifier before reporting native window readiness, and
reuse that store for lifecycle and final shutdown windows.

After the child exits, the runner starts the same owned bundle executable with
`--cleanup-profile <profile-identity>`. That helper removes only the derived named
store through the native completion API. Its total launch/removal/exit deadline
is 15 seconds; a timeout or failure invalidates the run before another process
starts. This cleanup is outside the shutdown timer. No default-store deletion,
store enumeration or browser termination is used to force cleanup.

## Workload and measurement boundaries

- Startup uses a parent stopwatch from process launch to receipt of each stdout
  marker. `startup_window_ms` is cumulative time to an adapter milestone, not
  isolated native-constructor duration. On macOS, the historical setup callback
  precedes its event loop, while replacement asynchronous creation and profile checks
  run with the event loop active. Browser work can overlap these stages
  differently. Neither milestone proves browser readiness or first paint.
  `startup_authorized_ipc_ms` has the same observable meaning for both adapters:
  the connected guest has completed its ready control call, then its
  acknowledgement reaches the host. On macOS, native foreground and document
  visibility checks precede that call. Earlier preflight IPC may already have
  succeeded, so this is not the first authorized IPC. It does not time the
  acknowledgement reply, first paint or a physical user interaction.
- Both adapters load the same HTML/JavaScript workload and validate all echo
  results. IPC has 50 warmup calls per size, then 1,500 sequential 1 KiB calls and
  100 sequential 256 KiB calls. Browser-observed p50/p95/p99 and completed calls
  per second include serialization, authorization, transport and dispatch.
  The application adapters use different managed representations: the historical
  echo clones the argument's `JsonElement`, while the replacement uses a typed
  `string` endpoint. The latter materializes a UTF-16 argument; a historical
  generated typed-string command would also deserialize it. These fixtures
  compare equal returned payloads, not equal command-side allocations. Do not
  attribute their entire allocation difference to transport or treat it all as
  removable overhead. A matched typed-command experiment must be reported
  separately without silently changing the historical comparison.
- Fast binary transfer validates every byte of 192 MiB of synthetic `0x5a` data
  in 4,096 chunks of 48 KiB, exercising repeated allocation and collection rather
  than only a short burst. The historical adapter demand-pulls a binary invoke per chunk;
  the replacement uses its bounded binary stream with two outstanding chunks.
  This compares equivalent delivered data and consumer work, with different
  transport models. Chunk latency measures consumer `next()` wait and can be
  zero for prefetched chunks; it is not an isolated transport latency.
- A second, 6 MiB transfer pauses the consumer for one second, asserts that producer
  reads remain at most 96 KiB ahead, then delays ten milliseconds per chunk.
  Both adapters perform those waits through the same authorized host delay
  endpoint (`Task.Delay`), avoiding browser timer throttling when a native window
  is occluded. Slow throughput includes one extra IPC per consumed chunk; the
  separate fast transfer has no artificial delay or delay IPC. Initial and slow
  stage document visibility are printed for diagnosing engine policy differences.
  The macOS runner rejects missing or hidden values at either existing document
  visibility checkpoint. These two samples do not prove continuous foreground
  ownership throughout the workload; a detected change invalidates the run.
  It measures sustained throughput, allocation and backpressure under that
  slow workload. The baseline generator reads nothing until the next pull.
- Allocation is `GC.GetTotalAllocatedBytes` across the .NET host during a stage.
  It includes host background activity and excludes Rust/native/browser heaps.
  Cross-runtime GC allocation is a diagnostic metric, not total allocation.
  Each stage also prints its absolute managed allocation and operation/chunk
  count; binary stages include delivered bytes and allocation per chunk. This
  keeps exact stage totals alongside normalized values, without reconstructing
  totals from rounded console averages. The runner rejects changed operation,
  chunk or byte counts and inconsistent allocation denominators. The counts and byte validation remain
  identical between adapters. Allocation profilers perturb execution and their
  sampled stack weights are diagnostic attribution, not replacement timing or
  exact per-stage allocation totals.
- Parent private bytes and CPU are measured after IPC in a three-second idle
  window, and again in a three-second windowless session after all views close.
  CPU is percent of one logical core. The windowless scenario does not attach
  menu/tray objects. Browser descendant CPU/memory is **not measured**; these
  results cannot establish total application memory or CPU improvements.
  Windows uses `Process.PrivateMemorySize64` (private committed bytes). Linux
  sums only the current process's `Private_Clean`, `Private_Dirty` and
  `Private_Hugetlb` in `/proc/self/smaps_rollup` (private resident bytes); its .NET
  private-memory property can include large virtual reservations and is not used.
  macOS uses the current process's Mach `phys_footprint`, labelled
  `physical_footprint_bytes`; it is not private committed or private resident bytes.
  This is a current parent-task ledger, not a peak or a sum of WebKit child
  footprints. Resource accounting shared with the engine can still affect it.
  Each fixture declares its memory counter and the runner rejects a mismatch.
  These OS-specific memory quantities are compared only within the same OS.
- Lifecycle creates and disposes 15 hidden native WebView windows, with parent
  memory at zero/five/fifteen and managed live bytes before/after a full
  GC. Creation completion is measured; page readiness/first paint is not.
  Short-lived growth is not a leak proof; longer soak tests are separate.
  The main view remains alive during lifecycle samples and closes before the
  windowless sample. Their difference can reflect view/context lifetime and
  asynchronous release; it is not a per-child leak estimate.
- After the unchanged three-second windowless sample, both adapters create one
  final hidden 500 by 350 native WebView with the same explicit profile. Its
  shared page awaits and validates an authorized echo reply, then acknowledges
  that reply through the control endpoint. The host waits for both native
  creation completion and this acknowledgement (at most 30 seconds) before
  printing `BENCH_SHUTDOWN_READY` and the result marker. The runner rejects a
  result without this readiness milestone; it proves working browser IPC, not
  first paint.
- `shutdown_after_result_ms` starts at that result marker, with the final WebView
  still alive. Both adapters immediately destroy it and stop/exit the session,
  with no artificial delay or windowless head start after the marker. This
  includes final native-owner release and any backend browser-exit observation
  awaited before the host process exits. It does not assert that the baseline
  waits for external browser descendants beyond its own process exit. Temporary
  profile deletion occurs afterward and is not timed. Explicit profiles balance
  both adapters; ephemeral-profile deletion is a different scenario. Earlier
  checkpoints without the final live WebView measured residual shutdown after
  the windowless sample and are not directly comparable for this metric.
  The runner retries deletion of only its owned synthetic profile for at most
  15 seconds after child exit. Failed cleanup invalidates the run before the
  next process can start; an original child failure is preserved alongside the
  cleanup failure.
- Published footprint sums the fixture's publish directory (the complete `.app`
  bundle on macOS) excluding PDB debug
  symbols. Use separate clean output directories for each mode. This is the
  uncompressed published application, not an installer/download size.

Exit code 3 requests review when at least 80% of replacement trials cross a
twofold median latency/CPU/private-bytes regression or a halving of throughput.
Latency additionally needs at least 1 ms difference (100 ms for startup/teardown), CPU
two percentage points, and private bytes 32 MiB. Allocation metrics are printed
without a pass threshold because the baseline uses a different native heap.
These are investigation thresholds, not performance guarantees. Investigate
measurement noise and implementation design before accepting a severe result.

## Supplemental binary tail diagnosis

`runner --tail-diagnostic <baseline-executable> <replacement-executable> 5` opts
both rebuilt adapters into additional post-stage analysis. It does not replace
the original frozen comparison or clear its review flags. `--tail-diagnostic
--validate <baseline-executable> <replacement-executable>` first checks that both
fixtures provide the diagnostic metrics. Keep the same engine, mode, profile,
payload, 4,096 chunks of 48 KiB and receive-credit capacity two.

The diagnostic uses the existing consumer `next()` wait durations; it adds no
per-chunk clocks, IPC or logging. After fast throughput and the managed allocation
counter stop, it analyzes the unsorted waits before the ordinary quantiles sort
them. It prints counts in `[0,1)`, `[1,2)`, `[2,3)` and `[3,+)` milliseconds,
the frequency and longest consecutive run of waits at least two milliseconds,
first wait, maximum wait and its zero-based index, count of waits at least
16 milliseconds, total wait, and p50/p95/p99/max of nonoverlapping 16-chunk wait sums.
The one-nanosecond numerical tolerance snaps only representation noise at a bin
boundary. Block sums exclude byte validation and work between `next()` calls;
they are not wall-clock completion latency for 16 chunks. Diagnostic allocation
ends before the additional analysis and should not silently replace the original
stage's allocation measurement.
The post-fast module import and analysis can also perturb subsequent slow,
idle and lifecycle measurements. Those optional-run values must not supersede
the corresponding frozen acceptance results.

After lifecycle sampling, a separate probe reads the browser clock at most
100,000 times or until it observes 25 elapsed milliseconds. It reports observed
positive step count and min/max, rather than claiming an exact underlying clock
resolution. Zero positive steps means unresolved resolution. This probe is
outside the measured stages. Pure helper checks run with:

```sh
node benchmarks/NetWiv.Desktop.Benchmarks/tail-diagnostics.test.mjs
```
