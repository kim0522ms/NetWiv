import { readFile, writeFile, mkdir, readdir, unlink } from 'node:fs/promises';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const source = resolve(root, 'packages/desktop-api/lib');
const target = resolve(root, 'src/NetWiv.Toolchain/Resources/netwiv-desktop.js');
const modules = resolve(dirname(target), 'Frontend');
const facade = Buffer.from("export * from './netwiv-desktop/index.js';\n");
const args = process.argv.slice(2);
if (args.length > 1 || (args.length === 1 && args[0] !== '--check')) {
  throw new Error('Usage: node scripts/sync-desktop-sdk.mjs [--check]');
}
let names;
try {
  names = (await readdir(source)).filter(name => name.endsWith('.js')).sort();
  if (!names.includes('index.js') || names.some(name => !/^[a-z][a-z0-9-]*\.js$/.test(name))) throw new Error();
} catch {
  throw new Error('Build packages/desktop-api before synchronizing its generated starter resource.');
}
const built = new Map(await Promise.all(names.map(async name => [name, await readFile(resolve(source, name))])));
const existing = await readdir(modules).catch(error => { if (error.code === 'ENOENT') return []; throw error; });
if (existing.some(name => !/^[a-z][a-z0-9-]*\.js$/.test(name))) throw new Error('Unexpected file in the owned generated frontend directory.');
if (args.includes('--check')) {
  const embedded = await readFile(target);
  if (!embedded.equals(facade) || JSON.stringify(existing.sort()) !== JSON.stringify(names)) {
    throw new Error('Starter SDK is stale. Run node scripts/sync-desktop-sdk.mjs after building packages/desktop-api.');
  }
  for (const [name, content] of built) {
    if (!(await readFile(resolve(modules, name))).equals(content)) throw new Error(`Starter SDK module is stale: ${name}`);
  }
  console.log(`PASS starter SDK matches all ${names.length} built frontend modules`);
} else {
  await mkdir(modules, { recursive: true });
  for (const [name, content] of built) await writeFile(resolve(modules, name), content);
  // This directory is exclusively generated here; names above cannot escape it.
  for (const name of existing) if (!built.has(name)) await unlink(resolve(modules, name));
  await writeFile(target, facade);
  console.log(`Updated the generated starter SDK and ${names.length} modules`);
}
