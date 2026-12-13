<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/brand/netwiv-banner-dark.svg">
  <img alt="NetWiv: Web frontends. C# backends. Native desktop apps." src="assets/brand/netwiv-banner-light.svg" width="100%">
</picture>

An independent .NET desktop framework using OS WebViews and an owned frontend SDK.

[Development preview](docs/desktop-replacement-coverage.md) · [Performance comparisons](benchmarks/README.md) · [Getting started](docs/desktop-toolchain.md) · [License](#license)

</div>

NetWiv runs application code, IPC policy, window lifetimes and tooling in .NET.
Windows uses Win32/WebView2, Linux uses GTK3/WebKitGTK 4.1, and macOS arm64 uses
AppKit/WKWebView through a narrow Objective-C ABI. The default build, generated
applications and package graph do not use Rust, Cargo, Tauri JavaScript or the
retired `NetWiv.Core` runtime.

**This is a development preview, not a GA or complete platform-acceptance claim.**
The independent implementation deliberately breaks the old C# API, frontend API,
configuration and storage formats. Old profiles and Stronghold files are not
opened or migrated automatically. Missing behavior never falls back to the old
runtime. Consult the [fixed replacement inventory](docs/desktop-replacement-coverage.md)
for implemented features, missing behavior and execution limits.

## Choose a toolchain

| Project | Branch | Local .NET tool | Frontend SDK | New release tags |
| --- | --- | --- | --- | --- |
| NetWiv Desktop (.NET) | `main` | `NetWiv.Toolchain` | `@netwiv/desktop` | `v*` |
| NetWiv Classic (Rust adapter) | `maintenance/rust` | `NetWiv.Cli` | `@netwiv/api` | `classic-v*` |

New features ship on Desktop. Classic receives security fixes, major regression
fixes and necessary OS or dependency updates. Existing Classic apps can keep
their current packages. Moving to Desktop requires porting the app.

Both tools provide `netwiv`. Keep one tool in each project's local manifest.
From the app root, run `dotnet tool restore` and `dotnet tool run netwiv -- dev`.
See [package setup](docs/release-packages.md#use-a-verified-local-feed) for feed
and version selection.

## Quick start

Use the .NET 10 LTS SDK for new apps and the target platform’s WebView
engine. Windows additionally needs WebView2 Runtime. Linux needs GTK3 and
WebKitGTK 4.1 in a desktop session. NativeAOT publishing needs the platform C/C++
compiler and linker. Maintainers building the macOS shim need Apple compiler tools.

New apps default to `net10.0`. The CLI accepts `--framework net8.0` or
`--framework net9.0` for existing projects. Both targets have reached Microsoft
end of support. The framework libraries still target `net8.0`.

From this source checkout:

```sh
dotnet build NetWiv.sln -c Release
dotnet run --project src/NetWiv.Toolchain -- init MyApp --framework-source .
dotnet run --project src/NetWiv.Toolchain -- dev --directory MyApp
dotnet run --project src/NetWiv.Toolchain -- build --directory MyApp --aot
```

Managed `dev` enables [Hot Reload](docs/desktop-toolchain.md#개발-중-핫-리로드)
by default. Use `--no-hot-reload` for full restarts or `--no-watch` to run once.
Stop the development session with Ctrl+C before publishing.

The starter contains an explicit C# endpoint, generated JSON/TypeScript contracts
and local HTML/JavaScript assets. Application restore/build does not execute Node
or Cargo. For React or another frontend build, configure its command and loopback
development server explicitly; the old six-template generator is reference-only.
For an existing frontend directory, use `init <directory> --integrate --assets dist`
to add an isolated .NET host. `dev --aot` selects Debug NativeAOT development.
See [integration and platform configuration](docs/desktop-toolchain.md#existing-frontend-integration-and-development).

The supported frontend entry point is [`@netwiv/desktop`](packages/desktop-api/README.md).
Its client authenticates each native document and offers typed endpoints,
cancellation and bounded response streams. Static C# registration uses
[`NetWiv.Desktop.Generators`](src/NetWiv.Desktop.Generators/README.md).
Existing `@netwiv/api` imports must be rewritten for the new contract.

For a local NuGet feed, use `scripts/pack-desktop.ps1 -Platform windows` (or the
selected supported platform) and follow the [toolchain guide](docs/desktop-toolchain.md).
No package publication is implied. `init --version <version> --source <feed>`
creates package references and application-scoped NuGet sources for that feed.
Installing the tool with `--add-source` does not configure app restore sources.

## Components and execution boundary

| Component | Purpose |
| --- | --- |
| `NetWiv.Desktop` and platform backends | Typed windows, child WebViews, native dispatch, permissions and document lifetimes |
| `NetWiv.Desktop.Assets` | Bounded immutable application assets and document-scoped file URLs |
| `NetWiv.Desktop.Services` / `Extensions` / `Integration` | Explicit desktop services, static plugins, application integration and cooperative lifecycle |
| `NetWiv.Desktop.Sdk` / `Generators` / `Bindings` | MSBuild assets, generated contracts and explicit guest operations |
| `NetWiv.Toolchain` | Project creation, development, publish and platform packaging |
| `NetWiv.Security.Vault` | New secret-storage format through the pinned libsodium C ABI |
| `NetWiv.Desktop.Blazor` | Microsoft's managed Razor renderer, with NativeAOT and trimmed publishing explicitly unsupported |

Windows x64 has focused native managed/NativeAOT and package-consumer checks.
Linux x64 validation is platform-specific; X11 results do not establish physical
Wayland acceptance. The new macOS arm64 shim requires native compilation and
execution on an Apple host. Compilation of its C# wrapper or old runtime results
does not establish new AppKit/WKWebView acceptance. macOS packages fail closed
without the built arm64 shim. macOS x64 is not an official package target.

Blazor's [standalone sample](samples/NetWiv.Desktop.BlazorApp) exercises real Razor
components in the platform WebView. Its managed Windows smoke covers DOM input,
JS interop, navigation, child authority denial and scope disposal. It does not
establish Linux/macOS Blazor runtime acceptance.

## Development and validation

```sh
dotnet run --project tests/NetWiv.Desktop.Tests -c Release
dotnet run --project tests/NetWiv.Desktop.Protocol.Tests -c Release
dotnet run --project tests/NetWiv.Toolchain.Tests -c Release
node tests/desktop-api/run.mjs
node scripts/sync-desktop-sdk.mjs --check
node tests/desktop-api/dependency-closure.mjs
node scripts/desktop-replacement-coverage.mjs --check
```

These are console test harnesses; `dotnet test` alone does not run them. Native
smokes and NativeAOT publish-and-execute checks are separate gates on each target
OS. Package generation alone does not prove install, upgrade, signing or removal.
See the [toolchain guide](docs/desktop-toolchain.md) and component READMEs for
precise commands and dependencies.

The [performance fixtures](benchmarks/README.md) compare the fixed original
runtime with the replacement using the same native engine and workload in
managed and NativeAOT modes. They measure startup, IPC, bounded binary transfer,
window lifecycle and parent-process memory/CPU separately. Repeated severe
regressions require investigation and redesign; functional replacement counts
alone do not establish performance or platform acceptance.

The retired solution and workflow definitions are preserved as text under
[`compatibility/legacy`](compatibility/legacy/README.md). Existing `src/NetWiv.Core`,
`src/NetWiv.Platform.*`, `src/NetWiv.Cli`, `packages/api`, old templates, Rust
sources and upstream conformance fixtures remain historical/reference sources.
They are excluded from the default product graph. Their historical documentation
and selected platform results do not describe acceptance of this implementation.
Compatibility inventories and their fixed comparison sources are retained.

## Project policy

NetWiv is maintained with AI coding agents, including Codex and Claude Code.
External participation is limited to bug reports; external pull requests, patches
and feature proposals are not accepted. See [CONTRIBUTING.md](CONTRIBUTING.md)
for maintainer validation and privacy requirements. Reports and replies do not
establish support or remediation commitments.

## License

NetWiv is licensed under [Apache-2.0](LICENSE-APACHE).
Copyright © 2026 kim0522ms and NetWiv contributors.

NetWiv is provided **AS IS**, subject to the warranty disclaimer and limitation
of liability in Sections 7 and 8 of that license. This README and the project's
development, review and validation guidance do not amend those terms or offer
additional warranties, indemnities or liability commitments. Applicable legal
requirements and any separate written agreement remain unaffected.

“Supported,” “implemented,” “validated” and similar descriptions identify
technical scope or observed results within the stated versions, environments
and test cases. They are not certifications of defect-free operation, security
or fitness for a particular purpose. Evaluate NetWiv for your own application
and deployment environment.

No service-level agreement, response or resolution time, ongoing maintenance,
security-update schedule or future release is promised by this project.
Roadmaps and development priorities may change or be discontinued.

The TAURI framework and other third-party components retain their original licenses and
copyright notices. See [NOTICE](NOTICE), [third-party notices](THIRD-PARTY-NOTICES.md)
and the preserved [TAURI MIT license](licenses/Tauri-MIT.txt).

---

TAURI® is a trademark of The Tauri Programme within the Commons Conservancy.
WRY and TAO are trademarks of The Tauri Programme within the Commons Conservancy.

NetWiv is an independent project. Its framework, plugins and templates are not affiliated with, endorsed by, or officially approved by The Tauri Programme within the Commons Conservancy.
