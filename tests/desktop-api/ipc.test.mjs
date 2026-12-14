import test from 'node:test'
import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { mkdtempSync, writeFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { netwivIpc } from '../../packages/desktop-api/vite.mjs'

test('opaque references follow lexical bindings and reject table escapes', async t => {
  const dir = mkdtempSync(join(tmpdir(), 'ipc-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const module = join(dir, 'endpoints.ts')
  const file = join(dir, 'ipc.contract.json')
  const schema = JSON.stringify({ endpoints: [{ id: 'Q-X', kind: 'invoke' }] })
  const hash = text => createHash('sha256').update('ipc-v1\n' + text).digest('hex')
  writeFileSync(module, 'generated')
  writeFileSync(join(dir, 'endpoints.schema.json'), schema)
  writeFileSync(file, JSON.stringify({ version: 1, opaque: true, moduleHash: hash('generated'),
    fingerprint: hash(schema), commands: { openArchive: 'Q-X' }, events: {}, fields: {} }))
  const plugin = netwivIpc({ contract: file })
  const context = {
    addWatchFile() {},
    resolve: async () => ({ id: module }),
    error(message, pos) { throw new Error(message + ' at ' + pos) }
  }
  plugin.buildStart.call(context)
  assert.equal(await plugin.transform.call(context, "import './index.js'", '/app/node_modules/lib/streams.js'), undefined)
  const transform = code => plugin.transform.call(context,
    "import {createCommands as make} from './endpoints'; const api = make(client); " + code, join(dir, 'app.ts'))
  const result = await transform("api['openArchive'](1);function f(api){return api.localOnly()}")
  assert.doesNotMatch(result.code, /openArchive/)
  assert.match(result.code, /api\.localOnly/)
  assert.match(result.code, /cQ\$X/)
  for (const example of ['api[key]()', 'api.missing()', 'Object.keys(api)', 'pass(api)', 'const o={api}',
    'export {api}', 'const x = api', 'import("./endpoints")']) {
    await assert.rejects(transform(example), /static generated IPC member.*at \d+/)
  }
  writeFileSync(module, 'stale')
  assert.throws(() => plugin.buildStart.call(context), /Inconsistent/)
})
