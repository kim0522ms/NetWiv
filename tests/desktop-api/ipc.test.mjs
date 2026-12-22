import test from 'node:test'
import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync, rmSync } from 'node:fs'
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

test('v2 project follows module aliases, helper functions, shared requests and nested event callbacks without runtime maps', async t => {
  const dir = mkdtempSync(join(tmpdir(), 'ipc-project-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const file = name => join(dir, name)
  const write = (name, text) => writeFileSync(file(name), text)
  const hash = text => createHash('sha256').update('ipc-v1\n' + text).digest('hex')
  const logicalKeys = { 'wire-term': 'term', 'wire-alt': 'term', 'wire-name': 'title', 'wire-frame': 'payload', 'wire-id': 'requestId' }
  const item = { properties: { 'wire-name': { type: 'string' } } }
  const request = { properties: { 'wire-term': { type: 'string' } } }
  const schema = JSON.stringify({ 'x-netwiv-key-map': hash(JSON.stringify(logicalKeys)), definitions: {},
    endpoints: [{ id: 's', kind: 'invoke', request, result: item },
      { id: 'l', kind: 'invoke', request, result: { items: item } },
      { id: 'm', kind: 'invoke', request: { properties: { 'wire-alt': {} } }, result: item }],
    events: { e: { properties: { 'wire-id': { type: 'number' }, 'wire-frame': item } } } })
  write('tsconfig.json', JSON.stringify({ compilerOptions: { lib: ['es2022'], paths: { '@/*': ['./*'] } }, include: ['*.ts'] }))
  write('endpoints.ts', 'generated')
  write('endpoints.schema.json', schema)
  write('ipc.contract.json', JSON.stringify({ version: 2, opaque: true, logicalKeys, arguments: {},
    moduleHash: hash('generated'), fingerprint: hash(schema), commands: { SEARCH: 's', LIST: 'l', OTHER: 'm' },
    events: { updated: 'e' }, fields: { label: 'wire-name' } }))
  const module = file('backend.ts')
  const sources = {
    backend: `import {createCommands} from './endpoints'
      export const api=createCommands(client)
      export const on=(event,handle)=>client.listen(event,handle)
      export const request=(event,handle)=>on(event, frame=>handle(frame.payload, frame.requestId))`,
    convert: `export function title(hit){return hit.title}
      export const saved = {title:"storage"}`,
    data: `import {api} from './backend'
      export async function load(input){const hit=await api.SEARCH(input);return hit}`,
    entry: `import {api,request} from './backend'
      import {load} from './data'
      import {title as read} from '@/convert'
      const search={term:'abc'}
      const [first, list]=await Promise.all([load(search),api.LIST({...search})])
      const [hit]=list.filter(h=>h.title)
      const [result]=await Promise.allSettled([api.SEARCH(search)])
      const same = x => x
      const last=await api.SEARCH(search).then(same).then(read)
      request('updated', (data, id)=>sink(data.title, id))
      sink(first.title,hit.title,result.value.title,last)`
  }
  const context = { addWatchFile() {}, resolve(name) { return { id: file(name.split('/').pop() + '.ts') } },
    error(message) { throw new Error(message) } }
  const plugin = netwivIpc({ contract: file('ipc.contract.json'), sharedClient: { module, name: 'api', events: ['on', 'request'] } })
  function start(entry) {
    sources.entry = entry
    for (const [key, value] of Object.entries(sources)) write(key + '.ts', value)
    plugin.buildStart.call(context)
  }
  const run = key => plugin.transform.call(context, sources[key], file(key + '.ts'))
  const entry = sources.entry
  start(entry)
  const convert = (await run('convert')).code
  assert.match(convert, /hit\["wire-name"\]/)
  assert.match(convert, /\{title:"storage"\}/)
  const backend = (await run('backend')).code
  assert.match(backend, /frame\["wire-frame"\], frame\["wire-id"\]/)
  assert.doesNotMatch(backend, /\.payload|\.requestId/)
  const output = (await run('entry')).code
  assert.match(output, /"wire-term":'abc'/)
  assert.doesNotMatch(output, /\.title|logicalKeys|\bterm\b:\s*["']wire/)
  assert.match(output, /data\["wire-name"\]/)
  assert.match(output, /result.value\["wire-name"\]/)
  assert.match((await run('data')).code, /return hit/)
  await plugin.transform.call(context, 'generated', file('endpoints.ts'))
  const audit = code => plugin.generateBundle.handler.call({ ...context, emitFile() {} }, {}, {
    'a.js': { type: 'chunk', fileName: 'a.js', code, dynamicImports: [] }
  })
  audit(output + convert + backend)
  for (const leak of [`{title:'wire-name'}`, `{"wire-term":"term"}`, `new Map([['wire-id','requestId']])`])
    assert.throws(() => audit(leak), /IPC key map/)
  await assert.rejects(plugin.transform.call(context, sources.convert + ' ', file('convert.ts')), /source changed/)
  for (const extra of ['read({title:"local"})', 'save(search)', 'save(first)', 'sink(first[key])',
    'send({...first})', 'const bad=()=>bad();api.SEARCH(bad())']) {
    start(entry + '\n' + extra)
    await assert.rejects(run('entry'), /Unresolved IPC payload/, extra)
  }
  start(entry + "\nconst make=()=>({term:'test'});api.SEARCH({...make(),term:'bad'})")
  await assert.rejects(run('entry'), /duplicate property/)
  start(entry + '\napi.OTHER(search)')
  await assert.rejects(run('entry'), /conflicting wire keys/)
  for (const leak of ['function leak(x){save(arguments);return x.title}', 'function leak(x){save({arguments});return x.title}',
    'function leak(x){const f=()=>save({arguments});f();return x.title}', 'function leak(x,y=arguments){save(y);return x.title}',
    'function leak(x,{y}={arguments}){save(y);return x.title}', 'const leak=function(x){save([...arguments]);return x.title}']) {
    start(entry + '\n' + leak + '\nleak(first)')
    await assert.rejects(run('entry'), /untracked arguments/, leak)
  }
  // A callback without parameters still receives the payload.
  for (const leak of ['list.filter(function(){save(arguments);return true})', 'list.find(function(){return arguments[0].title})',
    'list.map(function(){return arguments[0]})', 'const each=function(){save({arguments})}\nlist.forEach(each)',
    'api.SEARCH(search).then(function(){save(arguments)})', "request('updated', function(){save(arguments)})",
    'const run=function(get){save(arguments);return get()}\nconst got=await run(()=>api.SEARCH(search))\nsink(got.title)']) {
    start(entry + '\n' + leak)
    await assert.rejects(run('entry'), /untracked arguments/, leak)
  }
  // Array callbacks also receive the source array.
  for (const leak of ['list.forEach((row, ...rest) => {save(rest[1]);sink(row.title)})', 'list.map((...rest) => save(rest))',
    'list.forEach((row, index, rows) => save(rows))', 'const each=(row, ...rest)=>save(rest)\nlist.filter(each)',
    "request('updated', (data, ...rest) => {save(rest);sink(data.title)})"]) {
    start(entry + '\n' + leak)
    await assert.rejects(run('entry'), /callback parameters/, leak)
  }
  // A TypeScript this parameter is not an argument position.
  start(entry + `
    list.forEach(function(this: void, row, index){sink(row.title, index)})
    function typed(this: void, hit, note){return hit.title + note}
    sink(typed(first, 'x'))
    function ask(this: void, input){return api.SEARCH(input)}
    sink((await ask({term: 'typed'})).title)`)
  const typed = (await run('entry')).code
  assert.match(typed, /sink\(row\["wire-name"\], index\)/)
  assert.match(typed, /return hit\["wire-name"\] \+ note/)
  assert.match(typed, /ask\(\{"wire-term": 'typed'\}\)\)\["wire-name"\]/)
  for (const leak of ['list.forEach(function(this: void, row){save(row)})', 'function keep(this: void, hit){save(hit)}\nkeep(first)']) {
    start(entry + '\n' + leak)
    await assert.rejects(run('entry'), /dynamic or escaping value/, leak)
  }
  // A shared event helper may only call the handler with the traced payload.
  const backendSource = sources.backend
  const helper = (on, request) => `import {createCommands} from './endpoints'
      export const api=createCommands(client)
      export const on=${on}
      export const request=${request}`
  const listen = '(event,handle)=>client.listen(event,handle)'
  const project = 'on(event, frame=>handle(frame.payload, frame.requestId))'
  const direct = entry.replace('(data, id)=>sink(data.title, id)', 'data=>sink(data.payload.title)')
  assert.notEqual(direct, entry)
  for (const [request, consumer] of [
    [`(event,handle)=>{if(!handle||typeof handle!=='function')return;return ${project}}`, entry],
    [`(event,handle)=>{handle(null);return ${project}}`, entry],
    [`function(this: void,event,handle){return ${project}}`, entry],
    ['(event,handle)=>{if(handle)return on(event,handle)}', direct]]) {
    sources.backend = helper(listen, request)
    start(consumer)
    assert.match((await run('entry')).code, /sink\(data(\["wire-frame"\])?\["wire-name"\]/, request)
    await run('backend')
  }
  for (const [request, consumer] of [
    ["(event,handle)=>on(event, frame=>{handle({title:'local'});handle(frame.payload)})", entry],
    ['(event,handle)=>on(event, frame=>{handle(cache);handle(frame.payload)})', entry],
    [`(event,handle)=>{handle({title:'local'});return ${project}}`, entry],
    [`(event,handle)=>{save(handle);return ${project}}`, entry],
    [`(event,handle)=>{save({handle});return ${project}}`, entry],
    [`(event,handle)=>{handle.call(null,{title:'local'});return ${project}}`, entry],
    [`(event,handle)=>{const h=handle;h({title:'local'});return ${project}}`, entry],
    [`(event,handle)=>{const h=handle||noop;h({title:'local'});return ${project}}`, entry],
    [`(event,handle)=>{handle=noop;return ${project}}`, entry],
    [`function(event,handle){arguments[1]({title:'local'});return ${project}}`, entry],
    [`(event,handle)=>{on(event,handle);return ${project}}`, entry],
    ["(event,handle)=>{handle({payload:{title:'local'}});return on(event,handle)}", direct],
    ['(event,handle)=>{save(handle);return on(event,handle)}', direct]]) {
    sources.backend = helper(listen, request)
    start(consumer)
    await assert.rejects(run('entry'), /event handler also used outside|untracked arguments|ambiguous event forwarding/, request)
  }
  // The base helper receives its data from the transport, never from a literal.
  const base = direct.replace("request('updated'", "on('updated'").replace('{api,request}', '{api,on}')
  for (const on of ['(event,handle)=>client.listen(event,message=>handle(message.data))',
    '(event,handle)=>client.listen(event,message=>{const {data}=message;const value={...data};if(handle)handle(value)})',
    '(event,handle)=>client.listen(event,raw=>emit(handle,JSON.parse(raw)));function emit(h,value){h(value)}',
    'async (event,handle)=>{for await(const item of client.stream(event))handle(item);const next=await client.next(event);handle(next)}',
    '(event,handle)=>{const h=handle;handlers.add(h);return client.listen(event,h)}',
    '(event,handle)=>{if(last[event])handle(last[event]);return client.listen(event,data=>{last[event]=data;handle(data)})};const last={}',
    '(event,handle)=>{for(const item of queue)handle(item);return client.listen(event,data=>{queue.push(data);handle(data??{})})};const queue=[]',
    '(event,handle)=>client.listen(event,raw=>{const message=parse(raw);if(message.ok)handle(message.data)});const parse=raw=>{try{return {ok:true,data:JSON.parse(raw)}}catch{return {ok:false,data:null}}}',
    '(event,handle)=>{const state={last:null};client.listen(event,data=>{state.last=data;handle({...data,receivedAt:1})});if(state.last)handle(state.last)}',
    '(event,handle)=>start({event,handle});const start=({event,handle})=>client.listen(event,data=>handle(data))',
    // Requests, options and envelopes may use the same names as the payload.
    '(event,handle)=>{client.send(JSON.stringify({event,requestId:1}));client.addEventListener("message",message=>{const value=JSON.parse(message.data);if(value.event===event)handle(value.payload)});return client.listen(event,handle)}',
    '(event,handle)=>{client.request({requestId:1}).then(value=>handle(value));return client.listen(event,handle,{payload:true})}',
    '(event,handle)=>client.listen(event,raw=>{const {name,payload}=decode(raw);if(name===event)handle(payload)});const decode=raw=>{const value=JSON.parse(raw);return {name:value.name,payload:value.payload}}',
    '(event,handle)=>{const state={title:"feed",last:undefined};if(state.last)handle(state.last);return client.listen(event,data=>{state.last=data;handle(data)})}',
    '(event,handle)=>client.listen(event,data=>handle(same(data)));const same=value=>({...value});const page=same({title:"Settings",payload:1})',
    '(event,handle)=>client.listen(event,data=>{let node=data;while(node?.child||node?.next||node?.parent)node=node.child??node.next??node.parent;handle(node??data)})',
    'function(event,handle){let closed=false;const deliver=data=>{if(!closed)handle(data)};client.listen(event,deliver);return ()=>{closed=true}}']) {
    sources.backend = helper(on, listen)
    start(base)
    assert.match((await run('entry')).code, /on\("e", data=>sink\(data\["wire-frame"\]\["wire-name"\]\)\)/, on)
  }
  for (const on of ["(event,handle)=>{handle({payload:{title:'local'}});return client.listen(event,handle)}",
    "(event,handle)=>{handle.call(null,{payload:{title:'local'}});return client.listen(event,handle)}",
    "(event,handle)=>{const local={payload:{title:'local'}};handle(local);return client.listen(event,handle)}",
    "(event,handle)=>{let local;local={payload:{title:'local'}};handle(local);return client.listen(event,handle)}",
    "(event,handle)=>{handle(ready?initial:last);return client.listen(event,handle)};const initial={payload:{title:'local'}}",
    "(event,handle)=>{const all={first:{payload:{title:'local'}}};handle(all.first);return client.listen(event,handle)}",
    "(event,handle)=>{const {first}={first:{payload:{title:'local'}}};handle(first);return client.listen(event,handle)}",
    "(event,handle)=>client.listen(event,message=>{const {data={payload:{title:'local'}}}=message;handle(data)})",
    "(event,handle)=>{handle(empty());return client.listen(event,handle)};function empty(){return {payload:{title:'local'}}}",
    "(event,handle)=>{const h=handle;h({payload:{title:'local'}});return client.listen(event,h)}",
    "(event,handle)=>{emit(handle,{payload:{title:'local'}});return client.listen(event,handle)};function emit(h,value){h(value)}",
    "(event,handle)=>{for(const item of [{payload:{title:'local'}}])handle(item);return client.listen(event,handle)}",
    "(event,handle)=>client.listen(event,message=>handle(message.data??{payload:{title:'local'}}))",
    "(event,handle)=>{const deliver=data=>{if(open)handle(data)};deliver({payload:{title:'local'}});return client.listen(event,deliver)}",
    "(event,handle)=>{const send=make(handle);send({payload:{title:'local'}});return client.listen(event,send)};function make(h){return value=>h(value)}",
    "(event,handle)=>{client.listen(event,message=>safe(handle,message));safe(handle,{payload:{title:'local'}})};const safe=(h,value)=>{try{h(value)}catch{}}",
    "(event,handle)=>{handle(empty(1));return client.listen(event,handle)};const empty=id=>({payload:{title:'local'},requestId:id})",
    "(event,handle)=>client.listen(event,message=>handle({payload:message.body,requestId:message.id}))",
    "(event,handle)=>{Promise.resolve({payload:{title:'local'}}).then(handle);return client.listen(event,handle)}",
    "(event,handle)=>{seeds.forEach(seed=>handle(seed));return client.listen(event,handle)};const seeds=[{payload:{title:'local'}}]",
    "(event,handle)=>{cache.set('first',{payload:{title:'local'}});handle(cache.get(event));return client.listen(event,handle)};const cache=new Map()",
    "(event,handle)=>{const last={};last.value={payload:{title:'local'}};handle(last.value);return client.listen(event,handle)}",
    "(event,handle)=>{bus.on(event,handle);return client.listen(event,handle)};const bus={on(name,h){h({payload:{title:'local'}})}}",
    "(event,handle)=>{const item={event,handle};item.handle({payload:{title:'local'}});return client.listen(event,handle)}",
    "(event,handle)=>start({event,handle});const start=({event,handle:h})=>{h({payload:{title:'local'}});return client.listen(event,h)}",
    "(event,handle)=>{client.listen(event,message=>safe(handle,message));safe(handle,{payload:{title:'local'}})};const inner=(h,value)=>h(value);const safe=(h,value)=>{try{inner(h,value)}catch{}}",
    "(event,handle)=>hub.on(event,handle);class Hub{last={payload:{title:'local'}};on(event,h){h(this.last);return client.listen(event,h)}};const hub=new Hub()",
    "(event,handle)=>client.listen(event,message=>{const frame={};frame.payload=message.body;handle(frame)})",
    "(event,handle)=>{const state={count:0,first:{payload:{title:'local'}}};handle(state.first);return client.listen(event,handle)}",
    "(event,handle)=>{handle(JSON.parse(JSON.stringify({payload:{title:'local'}})));return client.listen(event,handle)}",
    "(event,handle)=>client.listen(event,message=>{message.payload=message.body;handle(message)})",
    "(event,handle)=>client.listen(event,message=>handle(named(message)));function named(value){value.payload=value.body;return value}",
    "(event,handle)=>{handle(same({payload:{title:'local'}}));return client.listen(event,data=>handle(same(data)))};const same=value=>value",
    "(event,handle)=>{Object.values(seeds).forEach(seed=>handle(seed));return client.listen(event,handle)};const seeds={first:{payload:{title:'local'}}}",
    "(event,handle)=>{let {last}=state;last={payload:{title:'local'}};handle(last);return client.listen(event,handle)};const state={}",
    "(event,handle)=>{setTimeout(handle,0,Object.freeze({payload:{title:'local'}}));return client.listen(event,handle)}",
    "function(event,handle){arguments[1]({payload:{title:'local'}});return client.listen(event,handle)}"]) {
    sources.backend = helper(on, listen)
    start(base)
    await assert.rejects(run('entry'), /event handler also used outside|untracked arguments/, on)
  }
  // Helpers can wrap a projecting helper. The transport shape stays with the innermost one.
  const chained = `import {createCommands} from './endpoints'
      export const api=createCommands(client)
      export const on=${listen}
      export const inner=(event,handle)=>on(event, frame=>{if(!frame.payload)return;handle(frame.payload)})
      export const request=(event,handle)=>inner(event,handle)`
  const chain = netwivIpc({ contract: file('ipc.contract.json'), sharedClient: { module, name: 'api', events: ['on', 'inner', 'request'] } })
  sources.backend = chained
  start(entry.replace('(data, id)=>sink(data.title, id)', 'data=>sink(data.title)'))
  chain.buildStart.call(context)
  assert.match((await chain.transform.call(context, sources.backend, file('backend.ts'))).code, /if\(!frame\["wire-frame"\]\)return;handle\(frame\["wire-frame"\]\)/)
  assert.match((await chain.transform.call(context, sources.entry, file('entry.ts'))).code, /data=>sink\(data\["wire-name"\]\)/)
  for (const request of [`(event,handle)=>{on(event, frame=>log(frame.requestId));return on(event,handle)}`,
    `(event,handle)=>{on(event, frame=>log(frame.requestId));return on(event, frame=>handle({payload:{title:'local'}}))}`]) {
    sources.backend = helper(listen, request)
    start(direct)
    await assert.rejects(run('entry'), /ambiguous event forwarding/, request)
  }
  // The checks apply to the implementation of an overloaded helper.
  sources.backend = `import {createCommands} from './endpoints'
      export const api=createCommands(client)
      export function on(event:'updated',handle:any):any
      export function on(event:string,handle:any):any
      export function on(event:string,handle:any){handle({payload:{title:'local'}});return client.listen(event,handle)}
      export const request=${listen}`
  start(base)
  await assert.rejects(run('entry'), /event handler also used outside[^]*data that the transport delivered/)
  sources.backend = backendSource
  // Application data must not reach an access that was rewritten for a payload.
  for (const [leak, reason] of [
    ['const show=h=>read(h);read(first);show(first);show({title:"local"})', /outside this IPC flow/],
    ['const show=h=>read(h);const outer=h=>show(h);outer(first);show(first);outer({title:"local"})', /outside this IPC flow/],
    ['const show=h=>read(h);read(first);list.map(show);show({title:"local"})', /outside this IPC flow/],
    ['const show=h=>sink(read(h));read(first);api.SEARCH(search).then(show);show({title:"local"})', /outside this IPC flow/],
    ['const cmp=({a,b})=>sink(a.title,b.title);cmp({a:first,b:hit});cmp({a:{title:"draft"},b:first})', /conflicting wire keys/],
    ['const cmp=({a,b})=>sink(a.title,b.title);cmp({a:first,b:hit});cmp({a:draft,b:first})', /conflicting wire keys/],
    ['const cmp=v=>sink(v.a.title,v.b.title);cmp({a:first,b:hit});api.SEARCH(search).then(x=>({a:x,b:draft})).then(cmp)', /conflicting wire keys/],
    ['const cmp=({row,...rest})=>sink(row.title,rest.old.title);cmp({row:first,old:hit});cmp({row:first,old:draft})', /ambiguous rest binding|conflicting wire keys/],
    ['const render=v=>sink(v.payload.title);on("updated",render);render({payload:first})', /conflicting wire keys/],
    ['const has=v=>"title" in v;has(first);has({title:first})', /conflicting wire keys/],
    ['for(var row of list)sink(row.title);for(var row of drafts)sink(row.title)', /redeclared variable/],
    ['function f(h){var h={title:"local"};return h.title};f(first)', /redeclared variable/],
    ['const saved=read<Saved>;read(first);saved({title:"local"})', /outside this IPC flow/]]) {
    start(entry.replace('{api,request}', '{api,on,request}') + '\n' + leak)
    await assert.rejects(run('entry'), reason, leak)
  }
  start(entry + `
    const cmp=({a,b,label,at})=>sink(a.title,b?.title,label.length,at)
    cmp({a:first,b:hit,label:first.title,at:1});cmp({a:first,b:null,label:'x',at:now})
    const pair=v=>sink(v.row.title,v.old.name)
    pair({row:first,old:draft})`)
  assert.match((await run('entry')).code, /a\["wire-name"\],b\?\.\["wire-name"\],label\.length,at\)[^]*v\.row\["wire-name"\],v\.old\.name/)
  start(entry + `
    const part=list.slice(0,1).map(row=>row.title)
    const newest=list.at(-1)
    sink(part,newest.title,list.toReversed()[0].title)
    const run=async get=>{const value=await get();return value}
    const kept=await run(()=>api.SEARCH(search))
    sink(kept.title)`)
  assert.match((await run('entry')).code, /row=>row\["wire-name"\]\)[^]*newest\["wire-name"\],list\.toReversed\(\)\[0\]\["wire-name"\][^]*sink\(kept\["wire-name"\]\)/)
  start(entry + '\nlist.reduce((sum,row)=>sum+row.title,"")')
  await assert.rejects(run('entry'), /unsupported array method reduce/)
  // An event without wire keys cannot share a helper that was rewritten for another event.
  const catalog = JSON.parse(readFileSync(file('ipc.contract.json'), 'utf8')), before = readFileSync(file('endpoints.schema.json'), 'utf8')
  const mixed = JSON.parse(before)
  mixed.events.p = { properties: { payload: { properties: { title: {} } }, requestId: {} } }
  const mixedText = JSON.stringify(mixed)
  write('endpoints.schema.json', mixedText)
  write('ipc.contract.json', JSON.stringify({ ...catalog, fingerprint: hash(mixedText), events: { ...catalog.events, plain: 'p' } }))
  start(entry + '\nrequest("plain", data=>sink(data.title))')
  await assert.rejects(run('entry'), /conflicting wire keys/)
  start("import {request} from './backend'\nrequest('plain', data=>sink(data.title))")
  assert.match((await run('entry')).code, /request\("p", data=>sink\(data\.title\)\)/)
  write('endpoints.schema.json', before)
  write('ipc.contract.json', JSON.stringify(catalog))
  // Whole-module access can hand out a rewritten function without naming it.
  for (const [use, bad] of [["const {title}=await import('./convert');title({title:'local'})", true], ["import('./convert').then(m=>m.title(draft))", true],
    ["import * as c from './convert';Object.values(c)", true], ["import * as c from './convert';c['title'](draft)", true],
    ['save(await import(`./${name}.ts`))', true], ["import.meta.glob('./c*.ts')", true], ["import.meta.glob(['./pages/**/*.ts','@/{convert,x}.ts'])", true],
    ["const {title}=await import(flag?'./convert':'./data');title(draft)", true], ["const {title}=await import('./convert' as string);title(draft)", true],
    ["import('./convert').then(({title})=>title(draft))", true], ["(import.meta as any).glob(['./*.ts'] as const)", true], ["import.meta.glob('./[c]onvert.ts')", true],
    ["import.meta.glob('./{x*,con*}.ts')", true], ["import {title} from 'app/convert';title(draft)", false], ["import.meta.glob(['./*.ts','!./convert.ts'])", false],
    ["((await import('./convert')) as any).title(draft)", true], ["export const m=await import('./convert')", true],
    ["const page=await import('./convert');sink(page.saved)", false], ["import('./convert').then(m=>({default:m.saved}))", false], ["import {lazy} from 'react';lazy(()=>import('./convert'))", false], ["const m=await lazy(()=>import('./convert'));m.title(draft)", true],
    ["void import('./convert')", false], ["const {saved}=await import('./convert');sink(saved)", false], ["import('./convert').then(({saved})=>sink(saved))", false],
    ["import * as c from './convert';sink(c.saved)", false], ["sink((await import('./convert')).saved)", false], ["import.meta.glob('./pages/*.ts')", false], ['import(url)', false]]) {
    sources.page = use
    start(entry)
    if (bad) await assert.rejects(run('convert'), /whole-module import|outside this IPC flow/, use)
    else assert.match((await run('convert')).code, /hit\["wire-name"\]/, use)
  }
  // A namespace member is a direct use of the exported function.
  sources.page = "import * as c from './convert';import {api} from './backend';const row=await api.SEARCH({term:'q'});sink(c.title(row));api.LIST({term:'l'}).then(rows=>rows.map(c.title))"
  start(entry)
  assert.match((await run('convert')).code, /hit\["wire-name"\]/)
  // A byte order mark must not shift the edits.
  const plainConvert = sources.convert
  sources.convert = '\uFEFF' + plainConvert
  start(entry)
  assert.equal((await run('convert')).code, (await plugin.transform.call(context, plainConvert, file('convert.ts'))).code)
  assert.match((await run('convert')).code, /return hit\["wire-name"\]\}/)
  sources.convert = plainConvert
  // TypeScript cannot resolve this alias, but Vite can.
  sources.page = "import {title} from 'app/convert';title(draft)"
  start(entry)
  await assert.rejects(run('page'), /not part of the TypeScript project/)
  // Another plugin can add an import before this one runs.
  sources.page = 'sink(1)'
  start(entry)
  await assert.rejects(plugin.transform.call(context, "import {title} from './convert';title(draft)", file('page.ts')), /not part of the TypeScript project/)
  // Tests belong to the project but not to the bundle. Exports name a function without using it.
  delete sources.page
  rmSync(file('page.ts'))
  write('convert.test.ts', "import {title} from './convert';title({title:'x'})")
  write('index.ts', "export {title} from './convert'")
  const convertSource = sources.convert
  sources.convert = 'function title(hit){return hit.title}\nexport {title}\nexport default title\nexport const saved = {title:"storage"}'
  start(entry)
  assert.match((await run('convert')).code, /hit\["wire-name"\]/)
  await assert.rejects(plugin.transform.call(context, "import {title} from './convert';title({title:'x'})", file('convert.test.ts')), /not part of the TypeScript project/)
  sources.convert = convertSource
  for (const name of ['convert.test.ts', 'index.ts']) rmSync(file(name))
  // Files outside the project are not analyzed, so they cannot use rewritten functions.
  start(entry)
  const foreign = (name, code) => plugin.transform.call(context, code, file(name))
  for (const [name, code] of [['old.js', "import {title} from './convert';title({title:'local'})"], ['old.js', "export * from './convert'"],
    ['old.js', "const m=await import('./convert');save(m)"], ['old.js', "(await import('./convert')).title({title:'local'})"], ['old.js', "const m=import.meta.glob('./*.ts')"], ['old.js', 'save(await import(`./${name}.ts`))'], ['old.js', "import {api} from './backend';api.SEARCH({term:'x'})"], ['App.vue', "<script setup>\nimport { title } from './convert'\n</script>"],
    ['App.svelte', "<script>import {api as a} from './backend'</script>"], ['App.vue', "<script>const m = () => import('./convert')</script>"]])
    await assert.rejects(async () => foreign(name, code), /not part of the TypeScript project/, name + code)
  for (const [name, code] of [['old.js', "import {saved} from './convert';sink(saved.title)"], ['old.js', "import './convert'"], ['old.js', "sink((await import('./convert')).saved)"], ['App.vue', "<script setup>\nimport { saved } from './convert'\nimport type { title } from './convert'\n</script>"]])
    assert.ok(!(await foreign(name, code)))
  // Property names and the arguments object of a nested function are unrelated.
  start(entry + '\nfunction keep(x){save({arguments:1}, local.arguments, function(){return arguments});return x.title} keep(first)')
  assert.match((await run('entry')).code, /return x\["wire-name"\]/)
  start(entry + '\nread({title:"plain"})')
  await assert.rejects(run('convert'), /outside this IPC flow/)
  start(entry + `
    const box = {row: first, title: 'plain'}
    sink(box.title, box.row.title)
    const later = async () => 'ready'
    later().then(() => api.SEARCH(search)).then(read)
    const rows = await Promise.all([1,2].map(() => api.SEARCH(search)))
    sink(rows[0].title)`)
  const more = (await run('entry')).code
  assert.match(more, /box\.title, box\.row\["wire-name"\]/)
  assert.match(more, /rows\[0\]\["wire-name"\]/)
  start(entry + `
    import {eventIds,fieldIds} from './endpoints'
    request(eventIds.updated, data => sink(data[fieldIds.label]))`)
  assert.match((await run('entry')).code, /data\["wire-name"\]/)
  start(entry + `
    import {eventIds} from './endpoints'
    const handle = data => sink(data.title)
    request(eventIds.updated, handle)
    unknown(eventIds.updated, handle)`)
  await assert.rejects(run('entry'), /outside this IPC flow/)
  start(entry + '\nconst fake = {then(f){save(f())}}; fake.then(()=>api.SEARCH(search))')
  await assert.rejects(run('entry'), /untracked callback/)
  start(entry)
  assert.equal((await run('entry')).code, output)
})

test('v2 project follows solution-style tsconfig references to the shared client', async t => {
  const hash = text => createHash('sha256').update('ipc-v1\n' + text).digest('hex')
  const logicalKeys = { 'wire-name': 'title' }
  const schema = JSON.stringify({ 'x-netwiv-key-map': hash(JSON.stringify(logicalKeys)), definitions: {}, events: {},
    endpoints: [{ id: 'r', kind: 'invoke', request: { properties: {} }, result: { properties: { 'wire-name': {} } } }] })
  const solution = path => JSON.stringify({ files: [], references: [{ path: './tsconfig.node.json' }, { path }] })
  const app = include => JSON.stringify({ compilerOptions: { composite: true, noEmit: true }, ...include })
  const layouts = {
    direct: { 'tsconfig.json': app({ include: ['src'] }) },
    referenced: { 'tsconfig.json': solution('./tsconfig.app.json'), 'tsconfig.app.json': app({ include: ['src'] }) },
    'entry only': { 'tsconfig.json': solution('./tsconfig.app.json'), 'tsconfig.app.json': app({ files: ['src/entry.ts'] }) },
    'nested and circular': { 'tsconfig.json': solution('./config'),
      'config/tsconfig.json': JSON.stringify({ files: [], references: [{ path: '..' }, { path: '../tsconfig.app.json' }] }),
      'tsconfig.app.json': app({ include: ['src'] }) }
  }
  const sources = {
    backend: "import {createCommands} from './endpoints'\nexport const api=createCommands(client)",
    convert: 'export function title(hit){return hit.title}',
    entry: "import {api} from './backend'\nimport {title} from './convert'\nsink(title(await api.READ({})))"
  }
  for (const [name, files] of Object.entries(layouts)) await t.test(name, async t => {
    const dir = mkdtempSync(join(tmpdir(), 'ipc-references-'))
    t.after(() => rmSync(dir, { recursive: true, force: true }))
    for (const folder of ['src', 'config']) mkdirSync(join(dir, folder))
    const all = { 'tsconfig.node.json': app({ files: ['vite.config.ts'] }), 'vite.config.ts': 'export default {}', ...files,
      'src/endpoints.ts': 'generated', 'src/endpoints.schema.json': schema,
      'src/ipc.contract.json': JSON.stringify({ version: 2, opaque: true, logicalKeys, arguments: {},
        moduleHash: hash('generated'), fingerprint: hash(schema), commands: { READ: 'r' }, events: {}, fields: {} }) }
    for (const [key, value] of Object.entries(sources)) all['src/' + key + '.ts'] = value
    for (const [key, value] of Object.entries(all)) writeFileSync(join(dir, key), value)
    const file = key => join(dir, 'src', key + '.ts')
    const context = { addWatchFile() {}, resolve: id => ({ id: file(id.split('/').pop()) }), error(message) { throw new Error(message) } }
    const plugin = netwivIpc({ contract: join(dir, 'src/ipc.contract.json'), sharedClient: { module: file('backend'), name: 'api' } })
    plugin.buildStart.call(context)
    const run = async key => (await plugin.transform.call(context, sources[key], file(key))).code
    assert.match(await run('convert'), /hit\["wire-name"\]/)
    assert.doesNotMatch(await run('entry'), /READ/)
  })
})

test('v2 keeps undeclared members of open DTOs while transforming declared nested members', async t => {
  const dir = mkdtempSync(join(tmpdir(), 'ipc-open-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const hash = text => createHash('sha256').update('ipc-v1\n' + text).digest('hex')
  const logicalKeys = { 'w-title': 'title', 'w-count': 'count' }
  const child = { properties: { 'w-title': {} }, additionalProperties: false }
  const open = { properties: { child }, additionalProperties: {} }
  const skip = { properties: { 'w-count': {}, child }, additionalProperties: {} }
  const union = { oneOf: [{ properties: { kind: { const: 'a' }, 'w-title': {}, child, plain: {} }, additionalProperties: false },
    { properties: { kind: { const: 'b' }, 'w-count': {} }, additionalProperties: {} }] }
  const schema = JSON.stringify({ 'x-netwiv-key-map': hash(JSON.stringify(logicalKeys)), definitions: {}, events: {},
    endpoints: [{ id: 'w', kind: 'invoke', request: open, result: open }, { id: 's', kind: 'invoke', request: skip, result: child },
      { id: 'u', kind: 'invoke', request: {}, result: union }] })
  const file = name => join(dir, name)
  writeFileSync(file('endpoints.ts'), 'generated')
  writeFileSync(file('endpoints.schema.json'), schema)
  writeFileSync(file('ipc.contract.json'), JSON.stringify({ version: 2, opaque: true, logicalKeys, arguments: {},
    moduleHash: hash('generated'), fingerprint: hash(schema), commands: { WRITE: 'w', SKIP: 's', UNION: 'u' }, events: {}, fields: {} }))
  const context = { addWatchFile() {}, resolve: async id => ({ id: file(id === 'backend' ? 'backend.ts' : 'endpoints.ts') }),
    error(message) { throw new Error(message) } }
  const plugin = netwivIpc({ contract: file('ipc.contract.json'), sharedClient: { module: file('backend.ts'), name: 'api' } })
  plugin.buildStart.call(context)
  const run = async code => (await plugin.transform.call(context, "import {api} from 'backend';" + code, file('app.ts'))).code
  const code = await run(`
    const row = await api.WRITE({child: {title: 'ok'}, extra: 42, 'other key': {title: 'raw'}})
    sink(row.child.title, row.extra, row['other key'].title, 'extra' in row)
    const {child: inner, extra, ...rest} = await api.WRITE({child: {title: 'ok'}})
    sink(inner.title, extra, rest.more)
    const result = await api.UNION({})
    sink(result.kind, result.count, result.plain, result.extra)
    if ('extra' in result) sink(result['other key'])
    sink((await api.SKIP({count: 1, child: {title: 'ok'}, extra: 1})).title)
  `)
  assert.match(code, /\{child: \{"w-title": 'ok'\}, extra: 42, 'other key': \{title: 'raw'\}\}/)
  assert.match(code, /row\.child\["w-title"\], row\.extra, row\['other key'\]\.title, 'extra' in row/)
  assert.match(code, /inner\["w-title"\], extra, rest\.more/)
  assert.match(code, /result\.kind, result\["w-count"\], result\.plain, result\.extra\)\s+if \('extra' in result\) sink\(result\['other key'\]\)/)
  assert.match(code, /\{"w-count": 1, child: \{"w-title": 'ok'\}, extra: 1\}/)
  const read = "const read = hit => hit.title;"
  for (const [bad, reason] of [
    ["api.WRITE({child: {title: 'ok', extra: 1}})", /unknown property extra/],
    ["api.WRITE({child: {title: 'ok'}, [name]: 1})", /dynamic property/],
    // Unknown names are dropped by the serializer. Do not hide a misspelled declared member.
    ["api.SKIP({Count: 1, child: {title: 'ok'}})", /differs only by case/],
    // An open variant can carry an untouched member of the same name.
    ["sink((await api.UNION({})).title)", /ambiguous union member/],
    ["sink((await api.UNION({}))['title'])", /ambiguous union member/],
    ["sink('title' in await api.UNION({}))", /ambiguous union member/],
    ["const {title} = await api.UNION({})", /ambiguous union member/],
    ["sink((await api.UNION({})).child.title)", /ambiguous union member/],
    ["sink((await api.UNION({})).Count)", /differs only by case/],
    ["sink((await api.WRITE({child: {title: 'ok'}})).hasOwnProperty('x'))", /inherited property/],
    // One property access cannot be both a transformed member and an untouched extension member.
    [read + "read(await api.WRITE({child: {title: 'ok'}})); read(await api.SKIP({count: 1, child: {title: 'ok'}}))", /conflicting wire keys/]
  ]) await assert.rejects(run(bad), reason, bad)
})

test('v2 checks raw members, recursive DTOs and requests that several commands share', async t => {
  const dir = mkdtempSync(join(tmpdir(), 'ipc-raw-'))
  t.after(() => rmSync(dir, { recursive: true, force: true }))
  const hash = text => createHash('sha256').update('ipc-v1\n' + text).digest('hex')
  const logicalKeys = { 'w-title': 'title', 'w-child': 'child', 'w-rows': 'rows', 'w-filter': 'filter', 'w-term': 'term', 'w-length': 'length' }
  const row = { $ref: '#/definitions/Row' }
  const schema = JSON.stringify({ 'x-netwiv-key-map': hash(JSON.stringify(logicalKeys)), events: {},
    definitions: { Row: { properties: { 'w-title': { type: 'string' }, 'w-child': { anyOf: [row, { type: 'null' }] }, 'w-rows': { items: row }, 'w-length': { type: 'number' }, note: { type: 'string' } } } },
    endpoints: [{ id: 'r', kind: 'invoke', request: {}, result: row }, { id: 'l', kind: 'invoke', request: {}, result: { properties: { 'w-child': {}, 'w-title': { type: 'string' } } } },
      { id: 'f', kind: 'invoke', request: { properties: { 'w-filter': { properties: { 'w-term': {} } } } }, result: {} },
      { id: 's', kind: 'invoke', request: { properties: { 'w-filter': {} } }, result: {} }] })
  const file = name => join(dir, name)
  writeFileSync(file('endpoints.ts'), 'generated')
  writeFileSync(file('endpoints.schema.json'), schema)
  writeFileSync(file('ipc.contract.json'), JSON.stringify({ version: 2, opaque: true, logicalKeys, arguments: {},
    moduleHash: hash('generated'), fingerprint: hash(schema), commands: { ROW: 'r', LOOSE: 'l', FIND: 'f', STORE: 's' }, events: {}, fields: {} }))
  const context = { addWatchFile() {}, resolve: async id => ({ id: file(id === 'backend' ? 'backend.ts' : 'endpoints.ts') }), error(message) { throw new Error(message) } }
  const plugin = netwivIpc({ contract: file('ipc.contract.json'), sharedClient: { module: file('backend.ts'), name: 'api' } })
  plugin.buildStart.call(context)
  const run = async code => (await plugin.transform.call(context, "import {api} from 'backend';const row=await api.ROW({});const loose=await api.LOOSE({});" + code, file('app.ts'))).code
  for (const bad of ['const f=x=>sink(x.child?.title);f(row);f(loose)', 'const f=x=>sink(x.child?.title);f(loose);f(row)', 'const f=({child:{title}})=>sink(title);f(row);f(loose)',
    "const q={filter:{term:'x'}};await api.FIND(q);await api.STORE(q)", "const q={filter:{term:'x'}};await api.STORE(q);await api.FIND(q)", "const go=q=>{api.FIND(q);api.STORE(q)};go({filter:{term:'x'}})",
    // A payload can have a member named length. Destructuring defaults must not end the check early.
    'const f=({a,b})=>sink(a.length,b.length);f({a:row,b:row});f({a:{length:3},b:row})',
    'const f=({a:{note="?",title},b})=>sink(note,title,b?.title);f({a:row,b:null});f({a:{title:"local"},b:row})'])
    await assert.rejects(run(bad), /conflicting wire keys/, bad)
  assert.match(await run("await api.FIND({filter:{term:'x'}});await api.STORE({filter:{term:'x'}});sink(loose.child.title,row.child?.title)"),
    /\{"w-filter":\{"w-term":'x'\}\}\);[^]*\{"w-filter":\{term:'x'\}\}\);sink\(loose\["w-child"\]\.title,row\["w-child"\]\?\.\["w-title"\]\)/)
  assert.match(await run('const walk=item=>item.title+item.rows.map(walk).join("");walk(row)'), /item\["w-title"\]\+item\["w-rows"\]\.map\(walk\)/)
  await assert.rejects(run('const walk=item=>item.title+item.rows.map(walk).join("");walk(row);walk({title:"local",rows:[]})'), /outside this IPC flow[^]*Other use: app\.ts:1:/)
  // A tree may project its payload, but the inner results of a recursive function are not traced.
  assert.match(await run('const node=x=>({title:x.title,children:x.rows.map(node)});const tree=node(row);sink(tree.title,tree.children[0].title)'), /title:x\["w-title"\],children:x\["w-rows"\]\.map\(node\)/)
  await assert.rejects(run('const node=x=>({item:x,children:x.rows.map(node)});const tree=node(row);sink(tree.item.title,tree.children[0].item.title)'), /recursive DTO return/)
  await assert.rejects(run('const last=x=>{const inner=last(x.child);sink(inner.title);return x};last(row).title'), /recursive DTO return/)
  // Optional properties may be left out. Results may come from several literals.
  assert.match(await run('const cell=({item,selected,prefix="-"})=>sink(prefix,item.title,selected);cell({item:row});cell({item:row,selected:true})'), /item\["w-title"\],selected/)
  const either = 'const load=async()=>{const item=await api.ROW({});if(!item)return {ok:false,item:OTHER};return {ok:true,item}};const {ok,item}=await load();sink(ok,item?.title)'
  assert.match(await run(either.replace('OTHER', 'null')), /item\?\.\["w-title"\]/)
  await assert.rejects(run(either.replace('OTHER', '{title:"local"}')), /conflicting wire keys/)
  assert.match(await run('const attempt=async get=>{try{return await get()}catch{return null}};const again=await attempt(()=>api.ROW({}));sink(again?.title,row.rows.findIndex(x=>x.title))'),
    /again\?\.\["w-title"\],row\["w-rows"\]\.findIndex\(x=>x\["w-title"\]\)/)
  await assert.rejects(run('list(row)'), /Call a function that this project declares/)
  await assert.rejects(run('row.rows.reduce((a,b)=>a+b.title,"")'), /unsupported array method reduce[^]*Map the rows/)
  await assert.rejects(run('sink((row.child??{title:"none"}).title)'), /default DTO[^]*choose its fallback/)
  // A property that is filled in later holds application data unless it is a plain value.
  const cell = 'const cell=({item,old,open})=>sink(item.title,old?.title,open);cell({item:row,old:row.child});'
  for (const bad of ['const v={item:row};if(flag)v.old={title:"draft"};cell(v)', 'const v={item:row,old:null};v["old"]=draft;cell(v)', 'const v={item:row};v.old=loose.child;cell(v)'])
    await assert.rejects(run(cell + bad), /conflicting wire keys/, bad)
  await assert.rejects(run(cell + 'const v={item:row,old:null};({old:v.old}={old:draft});cell(v)'), /assignment into a payload object/)
  await assert.rejects(run(cell + 'const fill=v=>{v.old=draft;cell(v)};fill({item:row})'), /assignment into a payload object/)
  assert.match(await run(cell + 'const v={item:row};v.open=true;v.old=null;cell(v)'), /old\?\.\["w-title"\],open/)
  // Shared functions that call each other repeatedly must not multiply the work.
  const levels = ['const f0=x=>x.title', ...[1, 2, 3, 4].map(n => `const f${n}=x=>f${n - 1}(x)+f${n - 1}(x)+(x.child?.note??"")`), ...Array.from({ length: 40 }, () => 'f4(await api.ROW({}))')]
  const began = performance.now()
  await run(levels.join(';'))
  assert.ok(performance.now() - began < 5000, 'analysis time')
  // Component files are parsed without a compiler. Comments and spacing must not hide an import.
  for (const code of ["<script setup>\nimport {\n  // the client (shared)\n  api,\n} from 'backend'\n</script>", "<script>import{api}from'backend'</script>", "<script>const m=await import(/* @vite-ignore */ 'backend')</script>",
    '<script>const m=await import(`backend`)</script>', '<script lang="ts">export const pick=<T>(x:T)=>x</script>\n<script setup lang="ts">import {api} from "backend"</script>',
    "<script>import type {x} from 'backend'</script><template><a @click=\"() => import('backend')\"/></template>",
    '<script setup lang="ts" generic="T extends Map<string, T>">const x=<HTMLElement>y;const m=await import("backend")</script>', "<template><a @click=\"() => import('backend')\"/></template><script>let a</script>", "---\nimport { api } from 'backend'\n---\n<p/>"])
    for (const name of ['App.vue', 'Page.astro']) await assert.rejects(async () => plugin.transform.call(context, code, file(name)), /not part of the TypeScript project/, name + code)
  await assert.rejects(async () => plugin.transform.call(context, "# Title\n\nimport { api } from 'backend'\n\nIt's text.", file('page.mdx')), /not part of the TypeScript project/)
  assert.ok(!(await plugin.transform.call(context, "<script>import 'backend'; import type {api} from 'backend'; // import {api} from 'backend'\n</script>", file('App.vue'))))
})
