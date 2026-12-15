import test from 'node:test'
import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { mkdtempSync, writeFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { netwivIpc, readIpcContract } from '../../packages/desktop-api/vite.mjs'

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

test('shared client and subscriptions resolve by module and lexical symbol in either build order', async t => {
  const dir = mkdtempSync(join(tmpdir(), 'ipc-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const generated = join(dir, 'endpoints.ts'), module = join(dir, 'backend.ts'), app = join(dir, 'app.ts')
  const file = join(dir, 'ipc.contract.json')
  const commands = Object.fromEntries(Array.from({ length: 529 }, (_, i) => [i ? 'unused' + i : 'CONFIG__GET', 'c-' + i]))
  const events = Object.fromEntries(Array.from({ length: 9 }, (_, i) => ['changed' + i, 'e-' + i]))
  const schema = JSON.stringify({ endpoints: Object.values(commands).map(id => ({ id, kind: 'invoke' })) })
  const hash = text => createHash('sha256').update('ipc-v1\n' + text).digest('hex')
  writeFileSync(generated, 'generated')
  writeFileSync(join(dir, 'endpoints.schema.json'), schema)
  const configure = opaque => writeFileSync(file, JSON.stringify({ version: 1, opaque, moduleHash: hash('generated'),
    fingerprint: hash(schema), commands, events, fields: {} }))
  configure(true)
  const plugin = netwivIpc({ contract: file, sharedClient: { module, name: 'backend', events: ['onBackendEvent', 'onRequest'] } })
  const context = {
    addWatchFile() {},
    resolve: async path => ({ id: path === '@backend' ? module : generated }),
    error(message, pos) { throw new Error(message + ' at ' + pos) }
  }
  const run = (code, id = app) => plugin.transform.call(context, code, id)
  const helper = `import {createCommands} from './endpoints'
    export const backend = createCommands({async invoke(endpoint,args,options){
      return invokeCommand(endpoint.id,args,options)
    }}) as Commands
    export function onBackendEvent(event,handler){return listen(event,handler)}
    export const onRequest = (name:string, cb:Function) => onBackendEvent(name, cb)`
  const imports = "import {backend as api, onBackendEvent as sub} from '@backend'; "
  const caller = imports + "api.CONFIG__GET({key:'DEFAULT_LIBRARY_MODE'}); sub('changed8', handler); function f(api){return api.localOnly()}"
  plugin.buildStart.call(context)
  const result = await run(caller)
  assert.doesNotMatch(result.code, /CONFIG__GET|changed8/)
  assert.match(result.code, /cc\$0\(api\)/)
  assert.match(result.code, /sub\("e-8", handler\)/)
  assert.match(result.code, /api\.localOnly/)
  assert.match(result.code, /DEFAULT_LIBRARY_MODE/)
  assert.doesNotMatch((await run(helper, module)).code, /createCommands/)
  const check = await run(imports + "type T = typeof api.CONFIG__GET; const x = Object.hasOwn(api, 'CONFIG__GET'); const y = Object.hasOwn(api, 'missing')")
  assert.match(check.code, /const x = true; const y = false/)
  const resolved = await run("import {onRequest} from '@backend'; const id='changed1'; onRequest(id, cb)")
  assert.match(resolved.code, /onRequest\("e-1", cb\)/)
  const direct = await run(imports + "import {eventIds} from './endpoints'; sub(eventIds.changed1, cb)")
  assert.match(direct.code, /sub\("e-1", cb\)/)
  assert.match((await run(caller)).code, /cc\$0\(api\)/)
  await assert.rejects(run(imports + "function f(Object){return Object.hasOwn(api,'missing')}"), /static generated IPC member/)
  for (const expr of ['api[key]()', 'api.missing()', 'pass(api)', 'export {api}', 'sub(name, handler)',
    "sub('unknown', handler)", 'const forward = sub', "import('@backend')"]) {
    await assert.rejects(run(imports + expr), /static generated IPC member/)
  }
  await assert.rejects(run("export * from '@backend'"), /static generated IPC member/)
  await assert.rejects(run(helper.replace('createCommands({', 'other({'), module), /shared client/)
  configure(false)
  plugin.buildStart.call(context)
  assert.equal(await run(helper, module), undefined)
  assert.equal(await run(caller), undefined)
})

test('v2 transforms only contract-bound payloads, including subscriptions, stream items and dictionary values', async t => {
  const dir = mkdtempSync(join(tmpdir(), 'ipc-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const generated = join(dir, 'endpoints.ts'), module = join(dir, 'backend.ts'), app = join(dir, 'app.ts')
  const file = join(dir, 'ipc.contract.json')
  const hash = text => createHash('sha256').update('ipc-v1\n' + text).digest('hex')
  const logicalKeys = { 'w-filter': 'filter', 'w-limit': 'limit', 'w-key': 'keyword', 'w-title': 'displayTitle', 'w-index': 'index' }
  const item = { $ref: '#/definitions/Hit' }
  const filter = { properties: { 'w-key': { type: 'string' } } }
  const request = { properties: { 'w-filter': filter, 'w-limit': {},
    dict: { additionalProperties: filter }, variant: { oneOf: [
      { properties: { kind: { const: -1 }, ...filter.properties } }, { properties: { kind: { const: 'none' } } }
    ] } } }
  const schema = JSON.stringify({ 'x-netwiv-key-map': hash(JSON.stringify(logicalKeys)),
    endpoints: [{ id: 's', kind: 'invoke', request, result: item }, { id: 'l', kind: 'stream', request: {}, result: item }],
    events: { e: item }, definitions: { Hit: { properties: {
      'w-title': { type: 'string' }, 'w-index': { additionalProperties: { items: item } }, raw: {} } } } })
  const catalog = { version: 2, opaque: true, logicalKeys, arguments: {}, moduleHash: hash('generated'), fingerprint: hash(schema),
    commands: { SEARCH: 's', LIST: 'l' }, events: { update: 'e' }, fields: { query: 'w-key', label: 'w-title' } }
  writeFileSync(generated, 'generated')
  writeFileSync(join(dir, 'endpoints.schema.json'), schema)
  writeFileSync(file, JSON.stringify(catalog))
  const context = { addWatchFile() {}, resolve: async path => ({ id: path === 'backend' ? module : generated }),
    error(message, pos) { throw new Error(message + ' at ' + pos) } }
  const plugin = netwivIpc({ contract: file, sharedClient: { module, name: 'api', events: ['on'] } })
  plugin.buildStart.call(context)
  const run = code => plugin.transform.call(context, "import {api,on} from 'backend';" + code, app)
  const call = "api.SEARCH({filter:{keyword:'x'},limit:2})"
  const inputs = readIpcContract(file)
  const result = inputs.schema.endpoints.find(e => e.id === inputs.contract.commands.SEARCH).result
  assert.equal(inputs.schema.definitions[result.$ref.split('/').pop()].properties['w-title'].type, 'string')
  const explicit = await run("import {fieldIds} from './endpoints'; const x=await api.SEARCH({filter:{[fieldIds.query]:'x'},limit:2}); sink(x[fieldIds.label])")
  assert.match(explicit.code, /\["w-key"\]:'x'/)
  assert.match(explicit.code, /x\["w-title"\]/)
  const { code } = await run(`
    const limit = 2, lookup = 'keyword'
    const local = {keyword:'public', displayTitle:'saved'}
    const result = await api.SEARCH({filter:{keyword:local.keyword},limit})
    sink(result && result.displayTitle,result?.index[lookup][0]['displayTitle'],local.displayTitle,result.raw.displayTitle)
    on('update', ({displayTitle: text}) => sink(text))
    for await (const row of api.LIST({})) sink(row.displayTitle)
    const {displayTitle} = await ${call}
    sink(displayTitle)
    const obj = {dict:{[lookup]:{keyword:'in'}},variant:{kind:-1,keyword:'tag'}}
    const answer = await api.SEARCH(obj)
    for (const child of answer.index.keyword) sink(child.displayTitle)
  `)
  const runtime = await plugin.transform.call(context, 'generated', generated)
  const lines = code.replace("import {api,on} from 'backend';", '').split('\n')
  assert.doesNotMatch(runtime, /keyword|displayTitle|SEARCH|logicalKeys/)
  assert.doesNotMatch(code, /\.SEARCH|\.LIST|\.index\[/)
  const received = [], calls = []
  const hit = { 'w-title': 'ok', 'w-index': { keyword: [{ 'w-title': 'nested' }] }, raw: { displayTitle: 'raw' } }
  const api = { async invoke(d, args) { calls.push(args); return hit }, async *stream() { yield hit } }
  const imports = lines.shift().match(/\{([^}]+)\}/)[1].replaceAll(' as ', ': ')
  const exports = await import('data:text/javascript,' + encodeURIComponent(runtime))
  const execute = new Function('exports', 'api', 'on', 'sink', 'const {' + imports + '}=exports;return (async()=>{' + lines.join('\n') + '})()')
  await execute(exports, api, (event, handler) => { assert.equal(event, 'e'); handler(hit) }, (...args) => received.push(...args))
  assert.deepEqual(calls[0], { 'w-filter': { 'w-key': 'public' }, 'w-limit': 2 })
  assert.deepEqual(calls[2], { dict: { keyword: { 'w-key': 'in' } }, variant: { kind: -1, 'w-key': 'tag' } })
  assert.deepEqual(received, ['ok', 'nested', 'saved', 'raw', 'ok', 'ok', 'ok', 'nested'])
  for (const bad of ['api.SEARCH({...args})', 'api.SEARCH({bad:0})', 'api.SEARCH(input)',
    'const x=await ' + call + ';export {x}', 'const x=await ' + call + ';export {x as y}',
    'const arg={limit:2}; api.SEARCH(arg);export {arg}',
    'const x=await ' + call + ';save(x)', 'const x=await ' + call + ';x[k]', 'on("update",external)'])
    await assert.rejects(run(bad), /Unresolved IPC payload/)
  writeFileSync(file, JSON.stringify({ ...catalog, logicalKeys: {} }))
  assert.throws(() => plugin.buildStart.call(context), /key map/)
  writeFileSync(file, JSON.stringify({ ...catalog, arguments: { SEARCH: { filter: 'w-limit' } } }))
  assert.throws(() => readIpcContract(file), /argument map/)
  writeFileSync(file, JSON.stringify({ ...catalog, version: 1 }))
  assert.throws(() => readIpcContract(file), /version/)
})
