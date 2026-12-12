# Independent development-preview package bundles

The default release workflow now packages the independent .NET implementation.
It only creates or updates **unpublished GitHub Release drafts** after its gates
pass. It never uploads packages to NuGet.org and never edits a published Release.
No release or registry publication is implied by this source change.

Use new `v*` tags on `main` for NetWiv Desktop and `classic-v*` tags on
`maintenance/rust` for NetWiv Classic. Earlier releases retain their original
tags. Check the CLI package ID when using an older feed. Keep feeds and tool
directories separate because both packages expose the same `netwiv` command.

This is a development preview, not a GA or complete platform-acceptance claim.
Hosted validation does not substitute for physical-device acceptance. Existing
license, warranty and support terms are [unchanged](../README.md#license).

## Package contents

The versioned bundle contains this explicit allowlist:

- `NetWiv.Desktop`, `.Assets`, `.Services`, `.Generators`, `.Extensions`,
  `.Integration`, `.Bindings`, `.Sdk` and optional managed-only `.Blazor`.
- `NetWiv.Desktop.Windows`, `.Linux` and `.MacOS` for Windows x64, Linux x64
  and macOS arm64 respectively.
- `NetWiv.Toolchain` and `NetWiv.Security.Vault`.

The release workflow includes all of these packages. A local platform feed made
without the optional vault native input may omit the vault. The macOS package
requires the actual arm64 Apple ABI shim; a source-only package cannot pass.
Vault release packaging requires the pinned libsodium 1.0.22 assets for all three
RIDs. Windows carries the official WebView2 loader. Linux binds installed system
toolkits through their C ABIs.

The ZIP includes `packages/`, licenses/notices, `SOURCE.txt` with the public source
revision and SHA-256 checksums. `scripts/desktop-release.py` rejects an unexpected
package, old-runtime dependency/payload, version mismatch, missing notice,
missing native asset or a native asset that differs from the tested inputs.
The old Core/Hosting/Platform/CLI/plugin package family is not bundled.

`NetWiv.Desktop.Blazor` pins Microsoft's managed 8.0.32 WebView renderer and
rejects NativeAOT and trimmed publishing. It does not inherit the desktop
backend's NativeAOT claim. Old experimental Hybrid AOT hosting is reference-only.

## Use a verified local feed

A fresh source checkout contains no prebuilt feed. On the selected platform:

```powershell
./scripts/pack-desktop.ps1 -Platform windows
```

The script uses the version in `Directory.Build.props` unless you pass `-Version`.
`-Platform linux` and `-Platform macos` select their platform. The latter requires
`-AppleLibraryPath` or the shim built at its documented source output path.
`-SodiumLibraryPath` includes a single-RID vault library; the all-RID release
instead uses `-SodiumNativeAssetsDirectory` with its complete `runtimes/` tree.
The script never downloads a native library or publishes a package.

After obtaining a validated feed, install `NetWiv.Toolchain` from its `packages`
directory (or the direct output of the local pack script) and run its current
`netwiv` command:

```powershell
$feed = (Resolve-Path './packages').Path
$version = 'REPLACE_WITH_THE_ACTUAL_VERSION'
dotnet tool install NetWiv.Toolchain --tool-path ./tools --version $version --add-source $feed
./tools/netwiv init MyApp --version $version --source $feed
Set-Location MyApp
dotnet tool restore
dotnet tool run netwiv -- --version
dotnet tool run netwiv -- build
```

`init --source` writes the application-scoped `MyApp/NuGet.Config` with the feed
and nuget.org. Tool installation's `--add-source` alone does not configure the
generated app's restore. Do not assume preview packages exist on nuget.org.
Commit the generated `dotnet-tools.json` so contributors restore the same
`NetWiv.Toolchain` version as the app packages. For an existing Desktop app
without a manifest, run `dotnet new tool-manifest` in the app root and then
`dotnet tool install --local NetWiv.Toolchain --version $version --add-source $feed`.
Keep the feed available to restores through NuGet configuration. Classic apps
should keep their own `NetWiv.Cli` manifest and matching Classic feed.
See the [toolchain guide](desktop-toolchain.md) for build modes and OS prerequisites.

## Maintainer gates

The tag-triggered workflow reuses the independent source CI. Each supported
native OS/architecture must build the SDK, run focused checks, publish and execute
native managed/AOT desktop and vault tests, run real managed Blazor interaction,
and exercise its package lifecycle fixture. macOS uses the official arm64 runner
label and verifies the actual process architecture; there is no Intel lane.

Only distributable C ABI assets are transferred between jobs. The bundle packs
the exact requested version into assemblies, NuGet IDs and the tool's embedded
starter version. Fresh native package-consumer jobs then install that feed and
exercise its generated application and packages before the draft stage.
Failed or unavailable Apple compilation/native execution blocks the three-RID
release; old macOS results cannot satisfy it. These workflow definitions have
not themselves been executed merely because they were added to source.

Windows fixture gates cover MSI/NSIS contents and isolated execution/removal;
Linux's default package fixture covers DEB; the macOS fixture verifies the app
and read-only DMG, including ad-hoc signature checks. Real-certificate signing,
other package formats, minimum OS and full installation/upgrade acceptance must
be described separately according to the actual checks performed. No real
signing credential, notarization expansion or public publication is introduced.

The retired workflow and bundle scripts remain reference material under
`compatibility/legacy` and their old source paths. They are not invoked by the
default product workflow. Upstream inventories and the fixed comparison
baseline remain intact; switching defaults does not turn gaps into passes.
