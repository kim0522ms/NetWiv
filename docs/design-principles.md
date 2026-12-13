# NetWiv design principles and frontend contract

These principles guide NetWiv APIs, development tools and runtime design.
NetWiv prioritizes .NET developer experience and stability while maintaining its own
desktop frontend contract.

## Core principles

NetWiv aims to be a WebView desktop framework that feels natural in .NET.
Pinned Tauri implementations are historical behavioral references; the current
runtime, tools and frontend contract belong to NetWiv. When goals conflict, prioritize .NET usability and
stability while considering complexity and long-term maintenance cost.

## Application by area

- **Frontend SDK:** Own the desktop public contract through `@netwiv/desktop`,
  maintained in `packages/desktop-api`. It has no Tauri guest dependency.
  Typed endpoints and explicit resource ownership take precedence over matching
  old method names or transport details.
- **Frontend entry point:** Applications use `@netwiv/desktop` for the owned
  client and extension factories. `packages/api` and upstream comparison tests
  are historical references, not alternate application paths. See the current
  [toolchain guide](desktop-toolchain.md).
- **C# SDK:** Provide corresponding concepts and functionality through idiomatic
  .NET APIs. Reproducing Rust syntax or expression patterns is not a goal.
- **Development tools:** Generators, NuGet, MSBuild, templates, solutions and IDE
  debugging may use independent designs suited to .NET development.
- **Internals:** .NET owns dispatch, object lifetimes, IPC policy and tooling.
  Platform OS ABIs and the narrow Apple shim are permitted. The default product
  must not depend on Rust adapters or silently fall back to the retired runtime.

## New features and compatibility

Design new features against the .NET SDK and `@netwiv/desktop` contracts.
Rust implementations and Tauri equivalents are optional references. New
features ship on `main` only. NetWiv Classic on `maintenance/rust` receives
security fixes, major regression fixes and necessary OS or dependency updates.

For changes to an existing contract or a claimed replacement, document the
following in the API or design reference. A failing test or unfinished feature
alone does not justify declaring an intentional difference.

- The observable change and affected platforms and versions.
- The rationale and compatible alternatives considered.
- The impact on existing applications and validation results.
- A migration path or replacement API for breaking changes.

The independent replacement explicitly breaks the old API, configuration,
profile and secret-storage formats. Automatic migration and compatibility with
those formats are not requirements. Explain the new contract and its limits;
an unsupported behavior still receives no functional replacement credit.

## Validation and reporting

The [fixed functional inventory](desktop-replacement-coverage.md) measures
adopted use cases against the original implementation. Distinguish deliberate differences, unimplemented behavior,
unverified behavior and passing comparisons. Deliberate differences and unrun
cases do not count as Tauri compatibility passes. Do not rewrite generated
upstream inventories to hide differences or retroactively change test evidence.

Report implementation coverage separately from target-OS execution and practical
application readiness. Run [comparative performance checks](../benchmarks/README.md)
with the same engine, workload and deployment mode. Investigate and redesign
repeated severe regressions; a larger feature count cannot excuse them.
These principles do not relax security, NativeAOT or testing standards.

## Scope

v1 focuses on desktop core functionality, including [signed application updates](desktop-toolchain.md#p0-자동수동-업데이트).
Mobile targets and expansion of distribution notarization are excluded from the project work
scope, not deferred milestones or release blockers. They must not be scheduled
unless the maintainer explicitly changes this scope. Unsupported APIs remain
visible in compatibility inventories. Existing CLI signing and packaging
support is separate. The [replacement inventory](desktop-replacement-coverage.md)
describes current support and limits; old compatibility inventories describe the
retired implementation.

Mobile-only APIs are excluded from the NetWiv frontend SDK, including its
public types and options. Their presence in the upstream compatibility inventory
does not make them part of the NetWiv SDK contract. Replacing the adopted Wry,
Tao, Muda, Tray-icon and remaining Rust toolchain paths is in scope. Source
existence alone does not establish their replacement's native acceptance.

These principles apply to new features and changes to existing functionality.
Changes to public APIs, supported platforms and distribution formats require
individual impact analysis and migration guidance.

---

TAURI® is a trademark of The Tauri Programme within the Commons Conservancy.

NetWiv is an independent project. Its framework, plugins and templates are not affiliated with, endorsed by, or officially approved by The Tauri Programme within the Commons Conservancy.
