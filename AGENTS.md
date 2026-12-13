# Repository working agreement

Read [CONTRIBUTING.md](CONTRIBUTING.md) for branch naming, review criteria,
real-device evidence and maintainer PR requirements. These apply to
agent-assisted work as well as manually written changes. They are internal
development criteria, not warranties, service commitments or an acceptance of
additional liability; see [license and support terms](README.md#license).

## Privacy before publication

- Do not implement evidence collection, environment inventories, diagnostic
  archives or validation-report retention/upload in product code, test helpers
  or CI/CD. Do not commit per-run reports, logs or ad-hoc evidence tools.
  Run functional checks and summarize their results and limits in the PR.
  Ordinary CI console output, data consumed by test assertions and distributable
  release artifacts are separate from evidence collection.
- Do not submit information that can identify the user or their personal
  environment in PRs, issues, commits, documentation, logs, screenshots or
  uploaded artifacts. Personal information includes indirect identifiers and
  combinations of environment details, not only names, passwords or secrets.
- Specific PC specifications and device, CPU, GPU or monitor model names are
  not required for validation evidence and must not be included by default.
  Use only the necessary execution type (physical, VM or headless), OS,
  architecture and relevant software versions; minimize even these details.
  Remove hostnames, account names, personal paths, network addresses, serial
  numbers and other identifying details before publication.
- If identifying information might be needed or its sensitivity is unclear,
  withhold it and discuss the exact information, purpose and disclosure scope
  with the user before submission. Permission to test, commit or open a PR is
  not permission to disclose personal environment information.
- Record the resulting agreement in the user's private local environment,
  outside the repository and uploaded artifacts, using a user-approved storage
  location. Record the agreed boundaries rather than copying sensitive values;
  do not put the private agreement in public project documentation. Consult it
  on later runs and seek new agreement before expanding disclosure.
- Review the actual outgoing PR body, complete diff and attached evidence for
  identifying information before publishing. Real-device evidence requirements
  do not override these privacy rules.

NetWiv is an independent .NET 8+ desktop framework. The default product is the
root `NetWiv.sln`, `src/NetWiv.Desktop*`, `src/NetWiv.Toolchain`,
`src/NetWiv.Security.Vault`, `packages/desktop-api` and `native/netwiv-apple`.
The maintainer explicitly authorizes breaking the retired API, configuration,
profile and storage formats. This is a development preview, not a GA declaration.

The product spelling and C# namespaces/NuGet IDs use `NetWiv`; CLI, configuration
and npm identifiers use lowercase `netwiv`.

## Product direction and references

- Develop new features on `main` for the independent .NET engine. No Rust
  implementation or Tauri parity review is required for a new desktop API.
  Keep NetWiv Classic on `maintenance/rust`. Backport only applicable security
  fixes, major regression fixes and necessary OS or dependency updates.
- C# owns policy, public SDK, dispatch, object lifetimes, source generation,
  tooling and packaging. Bind Windows/Linux OS ABIs directly; the macOS arm64
  Objective-C shim is limited to the documented ABI boundary.
- Default build, dev, test, pack and release paths must not run Cargo/rustc or
  acquire Rust adapters, Tauri guest packages or the retired Core/Platform runtime.
  Never add an old-runtime fallback for unsupported behavior.
- `@netwiv/desktop` in `packages/desktop-api` is the supported frontend contract.
  `packages/api`, old templates, `src/NetWiv.Core`, `src/NetWiv.Platform.*`,
  `src/NetWiv.Cli` and Rust sources are reference-only. Archived solution/workflow
  text is under `compatibility/legacy`; it is not an alternative product path.
- Preserve pinned upstream sources, licenses, generated compatibility inventories
  and the fixed benchmark baseline. Never rewrite their denominator or replace
  upstream imports to make incomplete new behavior appear compatible.
- Endpoint registration does not grant permission. Grants are explicit, denial
  wins, and document/native WebView identity must be rechecked at execution.
  Same-origin application JavaScript remains trusted.
- Prefer idiomatic .NET usability and stability. Report practical readiness and
  platform-native validation separately from upstream compatibility comparisons.

## Scope and execution boundary

- Targets are Windows x64/WebView2, Linux x64/GTK3/WebKitGTK 4.1 (X11 and native
  Wayland), and macOS 12+ arm64/AppKit/WKWebView. Results from the retired runtime
  do not establish acceptance of these new backends. Missing Apple compilation,
  packaged assets or native execution remain explicit blockers.
- macOS x64 is excluded from official CI and distribution. Do not restore Intel
  acceptance without a user scope change.
- The signed desktop updater is in scope for the independent .NET product.
  Apps opt in through `DesktopApplicationBuilder.Updater`. Support automatic and
  manual updates with `DesktopUpdater` and signed feeds from `netwiv update-feed`.
  Follow the [platform installation and recovery rules](docs/desktop-update-lifecycle.md).
- Mobile and expanded distribution notarization are excluded.
  Do not schedule them as deferred milestones or release blockers.
- Managed publishing is the default; `--aot` selects NativeAOT and cannot combine
  with `--framework-dependent`. Publish and execute AOT on the affected OS.
- `NetWiv.Desktop.Blazor` uses Microsoft's managed renderer and explicitly rejects
  NativeAOT and trimmed publishing. Do not transfer backend AOT claims to it.
- The app config is root `netwiv.conf.json` with the owned explicit schema.
  Old Tauri configs, profiles and Stronghold snapshots are not implicit inputs.
- Use the [toolchain guide](docs/desktop-toolchain.md) and
  [fixed replacement inventory](docs/desktop-replacement-coverage.md). Keep
  unsupported and unverified behavior visible; do not substitute a build or mock
  for a native execution gate.

## Change discipline

- Keep platform code behind shared contracts. Do not add platform branches to compatibility data or the command model.
- NativeAOT paths must avoid dynamic assembly loading, `Reflection.Emit`, runtime-generated serializers and reflection-based plugin discovery.
- Mark incomplete runtime behavior as unsupported or skipped in conformance reports. Never make a stub return a passing result.
- Run focused tests plus the NativeAOT gate appropriate to the changed platform. State any unavailable host/tool dependency precisely.
- Preserve unrelated work because multiple agents may work in this checkout concurrently.

## Native backend and execution discipline

- The default solution and package allowlist contain only the independent product.
- macOS packing requires the actual arm64 shim; missing artifacts fail closed.
- Consumers must not need Cargo or an Apple compiler. Maintainers build native assets explicitly.
- Batch Computer Use after implementation and automated validation checkpoints.
  Do not alternate individual edits with repeated manual GUI checks.

---

TAURI® is a trademark of The Tauri Programme within the Commons Conservancy.
WRY and TAO are trademarks of The Tauri Programme within the Commons Conservancy.

NetWiv is an independent project. Its framework, plugins and templates are not affiliated with, endorsed by, or officially approved by The Tauri Programme within the Commons Conservancy.
