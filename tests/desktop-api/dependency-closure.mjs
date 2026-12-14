import assert from 'node:assert/strict';
import { readFile, readdir } from 'node:fs/promises';
import { dirname, resolve, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '../..');
const solution = await readFile(resolve(root, 'NetWiv.sln'), 'utf8');
const projects = [...solution.matchAll(/"([^"\r\n]+\.csproj)"/g)].map(match => resolve(root, match[1].replaceAll('\\', '/')));
assert.ok(projects.length >= 9, 'The independent solution must include the production components.');
const allowed = /^(NetWiv\.Desktop(?:\.[A-Za-z]+)*|NetWiv\.Toolchain(?:\.(?:Tests|Windows\.Integration\.Tests))?|NetWiv\.Security\.Vault(?:\.Tests)?)$/;
const forbidden = /(?:tauri|(?:^|[.\/_-])wry(?:[.\/_-]|$)|(?:^|[.\/_-])tao(?:[.\/_-]|$)|muda|tray-icon|stronghold|netwiv[_-]native|NetWiv\.(?:Core|Platform|Plugin)\b)/i;
let assetsRead = 0;
for (const project of projects) {
  const name = project.split(/[\\/]/).at(-1).replace(/\.csproj$/, '');
  assert.match(name, allowed, `Unexpected project in the independent solution: ${name}`);
  const xml = await readFile(project, 'utf8');
  assert.doesNotMatch(xml, forbidden, `${name} must not restore or stage the replaced runtime.`);
  for (const [, path] of xml.matchAll(/<ProjectReference\s+Include="([^"]+)"/g)) {
    const target = resolve(dirname(project), path.replaceAll('\\', '/'));
    assert.ok(projects.includes(target), `${name} references a project outside the independent solution.`);
  }
  // Resolved assets, rather than only direct declarations, catch transitive regressions.
  const assets = JSON.parse(await readFile(resolve(dirname(project), 'obj/project.assets.json'), 'utf8'));
  for (const identity of Object.keys(assets.libraries)) assert.doesNotMatch(identity, forbidden, `${name}: ${identity}`);
  assetsRead++;
}
const frontend = JSON.parse(await readFile(resolve(root, 'packages/desktop-api/package.json'), 'utf8'));
assert.equal(frontend.name, '@netwiv/desktop');
assert.deepEqual(frontend.dependencies ?? {}, {}, 'The desktop client must remain self-contained.');
assert.deepEqual(frontend.optionalDependencies ?? {}, {}, 'The desktop client must not install optional runtime packages.');
// Only the Vite entry point needs the host project's TypeScript compiler.
assert.deepEqual(frontend.peerDependencies, { typescript: '>=5.4' });
assert.deepEqual(frontend.peerDependenciesMeta, { typescript: { optional: true } });

// An optional published consumer directory verifies shipped filenames as well.
// This supplements the restore graph; it is not an exhaustive binary import audit.
if (process.argv[2]) {
  const publish = resolve(process.argv[2]);
  async function visit(directory) {
    for (const item of await readdir(directory, { withFileTypes: true })) {
      assert.ok(!item.isSymbolicLink(), 'A publish closure must not escape through symlinks.');
      const path = resolve(directory, item.name);
      if (item.isDirectory()) await visit(path);
      else assert.doesNotMatch(relative(publish, path), forbidden, 'A replaced runtime was shipped.');
    }
  }
  await visit(publish);
}
console.log(`PASS independent solution and ${assetsRead} resolved dependency graphs; no replaced runtime packages`);
