<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/brand/netwiv-banner-dark.svg">
  <img alt="NetWiv: Web frontends. C# backends. Native desktop apps." src="assets/brand/netwiv-banner-light.svg" width="100%">
</picture>

**Build desktop apps for Windows, Linux, and macOS with a web UI and a C# backend.**

</div>

NetWiv renders your interface in the system WebView. Your .NET code manages windows, handles files, and controls which operations the page can call.

[Quick start](https://netwiv.github.io/start/) · [Documentation](https://netwiv.github.io/guides/) · [Examples](https://github.com/NetWiv/netwiv-examples) · [Download 0.4.1](https://github.com/kim0522ms/NetWiv/releases/tag/v0.4.1) · [한국어 문서](https://netwiv.github.io/ko/start/)

**0.4.1 · Development preview** — [What’s new](https://netwiv.github.io/guides/changes/) · [Platform coverage](https://netwiv.github.io/guides/api-status/)

## Why NetWiv?

- **Keep your frontend.** Use plain HTML and JavaScript, connect a React, Vue, Svelte, or Angular build, or write the UI in C# with Blazor.
- **Expose C# methods explicitly.** Declare endpoints, generate TypeScript contracts, and grant access to the pages that need them.
- **Iterate in a running app.** Managed Hot Reload applies supported C# edits while the window stays open. Call the edited method again to see the result.
- **Choose how to ship.** Include the .NET runtime by default, use an installed runtime, or compile a compatible app with NativeAOT. A minimal NativeAOT app measured **under 5 MB unpacked** on all three platforms.[^size]

## Run your first app

[Enter your project name and copy the setup commands or AI prompt →](https://netwiv.github.io/start/)

For a new app, install the **.NET 10 LTS SDK** and check the WebView requirements below. Download the [0.4.1 packages](https://github.com/kim0522ms/NetWiv/releases/tag/v0.4.1), [verify the checksums](https://netwiv.github.io/guides/release-packages/), and open a terminal in the parent directory of `packages`.

In Bash or Zsh, set the package path with `feed="$(cd ./packages && pwd)"`. In PowerShell, use `$feed = (Resolve-Path './packages').Path`. Then run these commands in the same terminal.

```sh
dotnet tool install NetWiv.Toolchain --tool-path ./tools --version 0.4.1 --add-source "$feed"
./tools/netwiv init MyApp --framework net10.0 --version 0.4.1 --source "$feed" --yes
cd MyApp
dotnet tool restore
dotnet tool run netwiv -- dev
```

A desktop window opens and displays **Hello World**. Stop the development session with Ctrl+C, then run `dotnet tool run netwiv -- build` to publish locally.

[Build from source](https://netwiv.github.io/guides/source/) · [Choose a frontend](https://netwiv.github.io/guides/choose/) · [Connect an existing app](https://netwiv.github.io/guides/integration/) · [Try Hot Reload](https://netwiv.github.io/guides/hot-reload/)

[Build NetWiv Notes in seven steps](https://netwiv.github.io/guides/notes-app/) or [compare the six frontend examples](https://github.com/NetWiv/netwiv-examples/tree/main/notes).

## Call C# from JavaScript

The HTML starter declares a C# method and gives it the public name `greet`.

```csharp
internal static class AppCommands
{
    [DesktopEndpoint("greet")]
    public static string Greet(string name) => "Hello " + name;
}
```

The host registers the generated endpoints and grants the local page access to `greet`. Registration alone grants no access.

```csharp
NetWiv.Desktop.Generated.DesktopEndpoints.Register(builder.Endpoints);
builder.Permissions.AllowLocal("greet");
```

The starter ships with the JavaScript client. If you use a bundler, import the same client from [`@netwiv/desktop`](packages/desktop-api/README.md). Change the argument in `wwwroot/app.js` to see a different greeting.

```js
import { connectDesktopClient, defineEndpoint } from './netwiv-desktop.js';

const client = await connectDesktopClient({ timeoutMs: 10000 });
const message = await client.invoke(defineEndpoint('greet'), 'Ada');
console.log(message); // Hello Ada
```

[Endpoint guide](https://netwiv.github.io/guides/endpoints/) · [Permissions](https://netwiv.github.io/guides/permissions/) · [C# API](https://netwiv.github.io/api/) · [Frontend SDK](https://netwiv.github.io/frontend/)

## Platforms and app size

| Target | System WebView | Minimal app, unpacked[^size] |
| --- | --- | ---: |
| Windows x64 | WebView2 Runtime | 3.52 MB |
| Linux x64 | GTK3 and WebKitGTK 4.1 on X11 or Wayland | 3.74 MB |
| macOS 12+ arm64 | WKWebView | 4.46 MB |

For NativeAOT, install the target platform’s native compiler and linker and publish with `dotnet tool run netwiv -- build --aot`. Blazor requires a managed build with trimming disabled. [Compare deployment options](https://netwiv.github.io/guides/deployment/).

## Work with a coding agent

Use [NetWiv Skills](https://github.com/NetWiv/skills) to give your agent the setup instructions and SDK conventions. Choose `netwiv-setup` to create or connect a project and `netwiv` to work on endpoints, permissions, and UI code.

**Codex**

```sh
codex plugin marketplace add NetWiv/skills
codex plugin add netwiv@netwiv
```

**Claude Code**

```text
/plugin marketplace add NetWiv/skills
/plugin install netwiv@netwiv
/reload-plugins
```

To inspect the project and generated contracts, [configure the MCP server](https://netwiv.github.io/guides/coding-agents/) with the app root as its working directory. For a package-based app, use `dotnet tool run netwiv -- mcp` as the stdio command.

## Project resources

[Release notes](https://netwiv.github.io/guides/changes/) · [Troubleshooting](https://netwiv.github.io/guides/troubleshooting/) · [Source and validation](docs/desktop-toolchain.md) · [Classic maintenance branch](https://github.com/kim0522ms/NetWiv/tree/maintenance/rust)

[^size]: Measurements use a hand-written NetWiv 0.4.0 app at commit `2989ca5`, built with .NET 8 NativeAOT in Release mode with embedded HTML, size optimizations, invariant globalization, and no external plugins or UI framework. Figures include all unpacked app files, including the signed macOS bundle, and exclude the system WebView and installer. Each app opened a window and rendered HTML in a VM. 1 MB = 1,000,000 bytes. [Measurement details](https://netwiv.github.io/guides/app-size/).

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
