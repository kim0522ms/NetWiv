import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { readFile, readdir } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import test from 'node:test';

const root = fileURLToPath(new URL('../..', import.meta.url));
const read = file => readFile(path.join(root, file), 'utf8');

test('the sole root solution owns the product graph and the legacy solution is text', async () => {
  assert.deepEqual((await readdir(root)).filter(name => /\.slnx?$/.test(name)), ['NetWiv.sln']);
  const solution = await read('NetWiv.sln');
  const projects = [...solution.matchAll(/"([^"\r\n]+\.csproj)"/g)].map(match => match[1]);
  assert.ok(projects.length >= 33);
  for (const project of projects) assert.match(project, /(?:NetWiv\.Desktop|NetWiv\.Toolchain|NetWiv\.Security\.Vault)/);
  assert.match(await read('compatibility/legacy/NetWiv.sln.txt'), /NetWiv\.Core/);
  assert.match(await read('tests/desktop-api/dependency-closure.mjs'), /'NetWiv\.sln'/);
});

test('default CI and release cannot route back into the retired build', async () => {
  const ci = await read('.github/workflows/ci.yml');
  const release = await read('.github/workflows/release.yml');
  assert.match(ci, /push:\s+branches: \[main\]\s+pull_request:\s+branches: \[main\]/);
  assert.match(release, /push:\s+tags: \['v\*'\]/);
  for (const workflow of [ci, release]) {
    assert.doesNotMatch(workflow, /rustup|cargo\s|build-native|pack-integration|NetWiv\.(?:Core|Platform|Cli|BlazorHybrid)\b|packages\/api|tests\/frontend-api/);
    assert.match(workflow, /osx-arm64/);
    assert.match(workflow, /ProcessArchitecture/);
    assert.doesNotMatch(workflow, /osx-x64|macos-\d+-intel|continue-on-error:\s*true/);
  }
  assert.match(ci, /--desktop-packages/);
  assert.match(ci, /PublishAot/);
  assert.match(ci, /samples\/NetWiv\.Desktop\.BlazorApp/);
  assert.match(ci, /Focused NativeAOT policy and lifetime checks/);
  assert.match(ci, /sh tests\/NetWiv\.Desktop\.MacOS\.Smoke\/run-native-binary-tests\.sh/);
  assert.match(ci, /sh tests\/NetWiv\.Desktop\.MacOS\.Smoke\/run-native-focus-tests\.sh/);
  assert.match(ci, /sh tests\/NetWiv\.Desktop\.MacOS\.Smoke\/run-native-navigation-tests\.sh/);
  assert.match(ci, /sh tests\/NetWiv\.Desktop\.MacOS\.Services\.Tests\/run-native-image-tests\.sh/);
  for (const fixture of ['raw-bootstrap', 'bootstrap']) {
    assert.ok(ci.includes(`node tests/desktop-api/${fixture}.test.mjs\n          if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }`)
      || ci.includes(`node tests/desktop-api/${fixture}.test.mjs\r\n          if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }`),
    `CI must execute the actual ${fixture} script and propagate failure`);
  }
  assert.match(ci, /--workflow-only --dev-aot/);
  assert.match(ci, /--desktop-packages --workflow-consumer/);
  assert.match(ci, /--package-feed[^\n]+--desktop-packages/);
  assert.match(ci, /--package-feed[^\n]+--workflow-consumer --dev-aot/);
  assert.match(ci, /--package-feed[^\n]+--installed-init-consumer/);
  for (const workflow of [ci, release]) {
    assert.match(workflow, /NUGET_PACKAGES: \$\{\{ github\.workspace \}\}\/\.packages/);
    assert.match(workflow, /bash scripts\/run-desktop-x11\.sh/);
    assert.match(workflow, /bash scripts\/desktop-ci-linux\.sh/);
  }
  assert.match(ci, /if: runner\.os == 'Linux'\s+shell: bash\s+run: bash scripts\/desktop-ci-linux\.sh '\$\{\{ matrix\.lane \}\}'/);
  const linuxSetup = await read('scripts/desktop-ci-linux.sh');
  assert.match(linuxSetup, /packages=\([^)]*desktop-file-utils shared-mime-info/);
  assert.match(linuxSetup, /xfwm4 x11-utils/);
  assert.match(linuxSetup, /libxcb-keysyms1 libxtst6/);
  const x11 = await read('scripts/run-desktop-x11.sh');
  assert.match(x11, /GDK_BACKEND=x11 GDK_SCALE=2 NETWIV_TEST_OWNED_X11=1/);
  assert.match(x11, /xfwm4 --compositor=off/);
  assert.match(x11, /_NET_SUPPORTING_WM_CHECK/);
  assert.match(release, /scripts\/desktop-release\.py bundle/);
  assert.match(release, /--package-version/);
  assert.match(release, /'--desktop-packages', '--workflow-consumer'/);
  assert.match(release, /'--workflow-consumer', '--dev-aot'/);
  assert.match(release, /'--installed-init-consumer'/);
  assert.match(release, /--draft/);
  assert.doesNotMatch(release, /dotnet nuget push|npm publish|gh release (?:edit|publish)/);
});

test('native IPC, restart, close, history, cursors and About gates execute published apphosts and block release', async () => {
  const ci = await read('.github/workflows/ci.yml');
  const native = ci.slice(ci.indexOf('      - name: Native managed and NativeAOT desktop'),
    ci.indexOf('      - name: Focused NativeAOT policy'));
  const services = ci.slice(ci.indexOf('      - name: Platform managed and NativeAOT desktop services'),
    ci.indexOf('      - name: Actual managed Blazor'));
  for (const block of [native, services]) {
    assert.match(block, /foreach \(\$aot in @\('false', 'true'\)\)/);
    assert.match(block, /dotnet publish[^\n]+--self-contained true -p:UseAppHost=true/);
    assert.match(block, /Join-Path \(Resolve-Path \$output\)/);
  }
  assert.match(native, /\$project -eq 'NetWiv\.Desktop\.Windows\.Smoke'/);
  assert.match(native, /\$project -eq 'NetWiv\.Desktop\.Linux\.Smoke'/);
  assert.match(native, /bash scripts\/run-desktop-x11\.sh \$binary --navigation-failures\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(native, /bash scripts\/run-desktop-x11\.sh \$binary --child-views\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(native, /bash scripts\/run-desktop-x11\.sh \$binary --devtools\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(native, /& \$binary --window-state-persistence\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(native, /& \$binary --devtools-policy\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(native, /& \$binary --restart-check\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(native, /& \$binary --history-zoom\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(native, /& \$binary --engine-options\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(native, /& \$binary --native-cursors\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  const mac = native.slice(native.indexOf("if ($project -eq 'NetWiv.Desktop.MacOS.Smoke')"));
  for (const flag of ['--navigation-failures', '--history-zoom', '--binary-replies', '--request-policy', '--ipc-checks', '--restart', '--close-policy']) {
    assert.ok(mac.includes(`& $binary ${flag}\n                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }`)
      || mac.includes(`& $binary ${flag}\r\n                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }`),
    `Published Mac smoke must check ${flag} and propagate failure`);
  }
  assert.match(native, /if \(\$IsLinux\) \{ bash scripts\/run-desktop-x11\.sh \$binary \}/);
  const linux = await read('tests/NetWiv.Desktop.Linux.Smoke/Program.cs');
  const fullLinux = linux.slice(linux.indexOf('if (!backend.IsNativeStateReleased'),
    linux.indexOf('async ValueTask<ResourceResponse> HandleResource'));
  let previousGate = -1;
  for (const gate of ['EventChecks.Run();', 'CreationChecks.Run();', 'HistoryChecks.Run();',
    'EngineOptionsChecks.RunIsolated();', 'RestartChecks.Run();', 'ActivationChecks.Run();']) {
    const position = fullLinux.indexOf('\n' + gate);
    assert.ok(position > previousGate, `Default Linux smoke must execute ${gate} in order`);
    previousGate = position;
  }
  assert.match(services, /@\('--native', '--dialogs'\)/);
  assert.match(services, /if \(!\$IsLinux\) \{\r?\n\s+& \$binary --images\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  assert.match(services, /if \(\$IsWindows\) \{\r?\n\s+& \$binary --about\r?\n\s+if \(\$LASTEXITCODE -ne 0\) \{ exit \$LASTEXITCODE \}/);
  const release = await read('.github/workflows/release.yml');
  assert.match(release, /validate:\r?\n\s+needs: version\r?\n\s+uses: \.\/\.github\/workflows\/ci\.yml/);
  assert.match(release, /bundle:\r?\n\s+needs: \[version, validate\]/);
});

test('the cutover preserves license and support terms verbatim', async () => {
  const current = await read('README.md');
  const baseline = execFileSync('git', ['show', 'c9ca245:README.md'], { cwd: root, encoding: 'utf8', windowsHide: true });
  assert.equal(current.slice(current.indexOf('## License')).replaceAll('\r\n', '\n'),
    baseline.slice(baseline.indexOf('## License')).replaceAll('\r\n', '\n'));
  assert.match(current, /development preview/i);
  assert.match(current, /@netwiv\/desktop/);
});

test('packing uses an explicit independent allowlist and propagates the requested version', async () => {
  const pack = await read('scripts/pack-desktop.ps1');
  assert.match(pack, /\[string\]\$Version/);
  assert.match(pack, /-p:Version=\$Version/);
  assert.match(pack, /NetWivAppleLibraryPath/);
  assert.doesNotMatch(pack, /Get-ChildItem.*NetWiv\.Plugin|NetWiv\.(?:Core|Platform|Cli|Hosting)\b/);
});
