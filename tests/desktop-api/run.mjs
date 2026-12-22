import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFile, mkdtemp, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../..', import.meta.url));
const source = path.join(root, 'packages/desktop-api');
const temporary = await mkdtemp(path.join(os.tmpdir(), 'netwiv-desktop-consumer-'));
function run(command, args, cwd) {
  const result = spawnSync(command, args, { cwd, encoding: 'utf8', windowsHide: true });
  assert.equal(result.status, 0, `Consumer check failed:\n${result.stdout}\n${result.stderr}`);
  return result.stdout;
}
function npm(args, cwd) {
  // Arguments are fixed test literals; untrusted paths are never shell arguments.
  return process.platform === 'win32' ? run('cmd.exe', ['/d', '/c', `npm ${args.join(' ')}`], cwd) : run('npm', args, cwd);
}
try {
  npm(['run', 'build'], source);
  run(process.execPath, ['--test', path.join(root, 'tests/desktop-api/runtime.test.mjs'),
    path.join(root, 'tests/desktop-api/streams.test.mjs'), path.join(root, 'tests/desktop-api/uploads.test.mjs'),
    path.join(root, 'tests/desktop-api/desktop.test.mjs'), path.join(root, 'tests/desktop-api/extensions.test.mjs'),
    path.join(root, 'tests/desktop-api/ipc.test.mjs')], root);
  const [packed] = JSON.parse(npm(['pack', '--json', '--pack-destination', '.'], source));
  const tarball = path.join(source, packed.filename);
  try {
    assert.equal(packed.name, '@netwiv/desktop');
    assert.ok(packed.files.some(file => file.path === 'lib/index.js'));
    assert.ok(packed.files.some(file => file.path === 'lib/index.d.ts'));
    for (const entry of ['vite.mjs', 'vite-keys.mjs', 'vite-project.mjs', 'vite.d.mts'])
      assert.ok(packed.files.some(file => file.path === entry), entry);
    assert.ok(packed.files.some(file => file.path === 'LICENSE-APACHE'));
    assert.ok(!packed.files.some(file => /^(?:src|tests|node_modules)\/|\.tgz$|package-lock\.json$/.test(file.path)));
    await copyFile(tarball, path.join(temporary, 'desktop.tgz'));
  } finally { await rm(tarball, { force: true }); }
  const manifest = JSON.parse(await readFile(path.join(source, 'package.json'), 'utf8'));
  assert.equal(manifest.dependencies, undefined);
  assert.deepEqual(Object.keys(manifest.devDependencies), ['typescript']);
  const consumer = { private: true, type: 'module', dependencies: { '@netwiv/desktop': 'file:./desktop.tgz' } };
  await writeFile(path.join(temporary, 'package.json'), JSON.stringify(consumer));
  npm(['install', '--no-audit', '--no-fund'], temporary);
  npm(['ci', '--no-audit', '--no-fund'], temporary);
  const modules = await readdir(path.join(temporary, 'node_modules'));
  assert.ok(!modules.includes('typescript'));
  assert.ok(!modules.includes('@tauri-apps'));
  await writeFile(path.join(temporary, 'runtime.mjs'), `import assert from 'node:assert/strict';
import { createDesktopClient, defineEndpoint } from '@netwiv/desktop';
await assert.rejects(createDesktopClient().invoke(defineEndpoint('app.test'), null), { code: 'unavailable' });
let receive;
let subscribed = false;
const bridge = { protocol: { major: 1, minor: 0 }, epoch: 'packed-document', assetBase: 'netwiv://app/',
  subscribe(listener) { receive = listener; subscribed = true; return () => { subscribed = false; }; },
  postMessage(json) { const message = JSON.parse(json); receive({ type: 'result', version: 1, epoch: this.epoch,
    id: message.id, ok: true, value: { greeting: 'Hello, ' + message.args.name } }); } };
const client = createDesktopClient(bridge);
assert.deepEqual(await client.invoke(defineEndpoint('app.greet'), { name: 'World' }), { greeting: 'Hello, World' });
client.dispose();
assert.equal(subscribed, false);
await assert.rejects(import('@netwiv/desktop/lib/index.js'), { code: 'ERR_PACKAGE_PATH_NOT_EXPORTED' });
await assert.rejects(import('@tauri-apps/api'), { code: 'ERR_MODULE_NOT_FOUND' });
`);
  run(process.execPath, ['runtime.mjs'], temporary);

  await writeFile(path.join(temporary, 'package.json'), JSON.stringify({ ...consumer, devDependencies: manifest.devDependencies }));
  npm(['install', '--no-audit', '--no-fund'], temporary);
  await copyFile(path.join(root, 'tests/desktop-api/public-types.ts'), path.join(temporary, 'public-types.ts'));
  await copyFile(path.join(root, 'tests/desktop-api/extensions-types.ts'), path.join(temporary, 'extensions-types.ts'));
  await copyFile(path.join(root, 'tests/desktop-api/desktop-types.ts'), path.join(temporary, 'desktop-types.ts'));
  const compiler = path.join(temporary, 'node_modules/typescript/bin/tsc');
  for (const [module, resolution] of [['NodeNext', 'NodeNext'], ['ESNext', 'Bundler']]) {
    run(process.execPath, [compiler, '--strict', '--noEmit', '--module', module, '--moduleResolution', resolution,
      '--target', 'ES2022', 'public-types.ts', 'extensions-types.ts', 'desktop-types.ts'], temporary);
  }
  run(process.execPath, ['--input-type=module', '-e', "import { netwivIpc } from '@netwiv/desktop/vite'"], temporary);
  console.log('PASS desktop SDK: runtime regressions, packed install, NodeNext/Bundler types, independent dependency graph');
} finally {
  assert.equal(path.dirname(temporary), os.tmpdir());
  assert.ok(path.basename(temporary).startsWith('netwiv-desktop-consumer-'));
  await rm(temporary, { recursive: true, force: true });
}
