# Create a React app from packages

> Historical reference for the retired Rust-adapter implementation. These commands,
> APIs and validation results do not describe the independent .NET runtime.
> Use the [current toolchain guide](desktop-toolchain.md) and
> [replacement inventory](desktop-replacement-coverage.md) for the active product.


Use the NetWiv CLI to create a desktop application with a React frontend and
C# backend. Use the `packages/` directory from a published
[Release bundle](release-packages.md), a separately supplied NuGet feed, or one
built from source. Release availability depends on maintainer publication;
cloning the repository does not provide a prebuilt package feed.
To create packages yourself, see [framework development](development.md#create-a-local-package-feed).
Full TAURI® compatibility and release validation remain incomplete.
New projects default to React 18 and .NET 10. Agents confirm these version
choices before creating files; see [bootstrap version choices](coding-agents.md#bootstrap-version-choices).
For a shared Razor UI with managed desktop development and deployment,
optional experimental NativeAOT Hybrid or WebAssembly execution, see the optional
[NetWiv.BlazorHybrid guide](blazor-hybrid.md).
With the package feed below, select that layout using
`netwiv new MyBlazorApp -t blazor-hybrid --source $feed`, then run
`dotnet run --project src-netwiv` from the new directory. Its Debug mode uses
managed Hybrid on the supported desktop platforms in both Debug and Release.
Set `NetWivBlazorTargetFramework` in the generated `Directory.Build.props` to
`net8.0` or `net9.0` to change the default .NET 10 target and matching component
packages together. Choose WebAssembly with
`--blazor-mode WebAssembly`. Experimental NativeAOT Hybrid requires
`netwiv build --no-bundle --aot --blazor-mode Hybrid --experimental-blazor-aot`.

## Prerequisites

- Windows: .NET 10 or later SDK for the default starter, WebView2 Runtime and a Node.js version supported by the
  template. The React template declares Node.js `^20.19.0 || >=22.12.0`.
- Windows NativeAOT builds: Visual Studio C++ Build Tools and Windows SDK.
- Linux: .NET 10 or later SDK for the default starter, GTK3, WebKitGTK 4.1 and Node.js; NativeAOT additionally needs its native build dependencies.
  Build Linux distributions on a Linux host. See [Linux X11 and Wayland](linux.md)
  for desktop-session requirements and platform limits.
- macOS 12+: .NET 10 or later SDK for the default starter and the template's Node.js version. NativeAOT
  additionally needs Xcode Command Line Tools. WKWebView/AppKit are supplied by macOS. Use SDK and native package
  assets for the Mac's architecture; see the [macOS guide](macos.md).
- A feed containing matching versions of `NetWiv.Cli`, the SDK and native runtime
  packages. Ordinary React app development does not require Cargo.

For an explicitly selected .NET 8 or 9 app, pass `--framework net8.0` or
`--framework net9.0` to `netwiv new` and use a supporting SDK.

## Create the project

The following example uses PowerShell. Replace `$feed` and `$version` with your
actual package directory and version, then run from the parent directory in
which you want to create the project. `PACKAGE_VERSION` is a placeholder, not an
installable version.

```powershell
$feed = 'C:\path\to\packages'
$version = 'PACKAGE_VERSION'

dotnet tool install --global NetWiv.Cli --version $version --add-source $feed
netwiv new MyNetWivApp --template react --source $feed
Set-Location MyNetWivApp

npm ci
npm run desktop:dev
```

If the global tool is already installed, use `update` instead of `install`.
The generated JS/TS app includes `vendor/netwiv-api`; `npm ci` installs it as
`@netwiv/api` with its privately bundled implementation; it does not install
separate Tauri core or plugin guest packages. Generated command
bindings and new desktop frontend calls use this facade. See
[frontend SDK usage and migration](frontend-api.md).

On Linux/macOS, the same PowerShell commands work with the corresponding feed path.
For macOS Terminal (zsh), use:

```sh
feed='/absolute/path/to/packages'
version='PACKAGE_VERSION'
dotnet tool install --global NetWiv.Cli --version "$version" --add-source "$feed"
export PATH="$HOME/.dotnet/tools:$PATH"
netwiv new MyNetWivApp --template react --source "$feed"
cd MyNetWivApp
npm ci
npm run desktop:dev
```

`netwiv new` configures SDK references, the version in `.config/dotnet-tools.json`
and the NuGet feed. See [creation options](project-creation.md#creation-options)
to change the name, output directory or identifier.

`desktop:dev` restores the local CLI, generates bindings, starts Vite and launches
the app. React edits update the frontend; C# edits regenerate bindings and
restart the backend. Press Ctrl+C in the starting terminal to stop the session.

## Connect C# and React

`[Command]` methods in `src-netwiv/Program.cs` implement the backend.
`.InvokeHandler("greet")` selects the exposed command. React calls the generated
function:

```jsx
import { commands } from './generated/commands.js';

const result = await commands.greet({ name: 'NetWiv' });
```

`src/generated/commands.js` and `commands.d.ts` are generated during the build;
do not edit them manually. When adding a JSON DTO, add `JsonSerializable` to the
C# `AppJsonContext`. Unsupported custom serialization produces a build error
rather than a guessed type.

TypeScript names use a wire-direction suffix: C# `Greeting` becomes
`GreetingOutput` for results, while input DTOs use `Input`. Import
`GreetingOutput`, not `Greeting`, from `./generated/commands.js`. See the
[generator reference](frontend-generator.md) for serialization support and
[DTO naming](frontend-generator.md#readable-dto-names). Permissions, command
cancellation and resource ownership are described in the [C# SDK](csharp-api.md).

Frontend event subscriptions need explicit `core:event:allow-listen` and
`core:event:allow-unlisten` grants even when application commands work without
an application manifest. Await registration and handle errors before triggering
backend work. See [event delivery](csharp-api.md#event-delivery) for the builder
and frontend examples, and [command errors](csharp-api.md#command-errors) for safe
user-facing validation messages and string rejection handling.

## Solutions and IDEs

The generated `MyNetWivApp.sln` includes the C# project and a `.Frontend.esproj`.
Use the C# project as the IDE launch target. See
[using the generated app](project-creation.md#use-the-generated-app) for build
integration and development-server workflows. Actual Rider/Visual Studio solution
loading and debugging validation remain incomplete.

## Publish an executable

Consumer apps use regular .NET by default. NativeAOT is optional: pass `--aot`
to `netwiv build`, or `-p:PublishAot=true` to `dotnet publish`. See
[deployment modes](deployment.md) for runtime requirements and existing-app migration.

Run from the project root:

```powershell
npm run build
dotnet publish src-netwiv -c Release -r win-x64 --self-contained true -p:PublishAot=false -p:PublishTrimmed=false -o publish/win-x64
& ./publish/win-x64/MyNetWivApp.exe
```

Distribute the **complete publish directory**, including the executable and
native DLL/SO/dylib files. On Linux, publish for `linux-x64` and use that output's executable.
On macOS, publish for `osx-arm64` on Apple Silicon. Keep the generated synchronous `Main` entry point: AppKit's event
loop must run on the process main thread.

For a macOS app bundle and disk image, use the CLI from the project root:

```sh
dotnet tool restore
dotnet tool run netwiv -- build --target osx-arm64 --bundles app,dmg --no-sign
```

The outputs are under `target/osx-arm64/release/bundle/`. `--no-sign` still renews the required ad-hoc executable
signature; it does not provide Developer ID trust. Read the
[signing and distribution limits](macos.md#bundles-and-signing) before distribution.

The deployed app does not need Node.js or Vite, but still requires the OS WebView
dependencies. See [support and validation](implementation-status.md) for installer
and signing coverage.

## Next steps

- Choose another frontend from the [template matrix](template-coverage.md).
- Read [plugin configuration](plugin-configuration.md) and
  [feature limits](official-plugins.md), then register only the plugins you need.

---

TAURI® is a trademark of The Tauri Programme within the Commons Conservancy.

NetWiv is an independent project. Its framework, plugins and templates are not affiliated with, endorsed by, or officially approved by The Tauri Programme within the Commons Conservancy.
