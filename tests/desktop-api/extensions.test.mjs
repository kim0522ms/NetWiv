import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
const sdk = await import(process.env.NETWIV_DESKTOP_API_MODULE
  ? pathToFileURL(process.env.NETWIV_DESKTOP_API_MODULE).href : '../../packages/desktop-api/lib/index.js');
const { createDesktopClient, createFileSystemClient, createFileHandleClient, createHttpClient, createProcessClient,
  createJsonStoreClient, createSharedStoreClient, createSqliteClient, createWebSocketClient, createFileTransferClient,
  createUtilityClient, createOpenerClient, extensionInt64, ExtensionFileMode, ExtensionFileAccess, ExtensionSeekOrigin,
  ExtensionLogLevel, FileChangeKind } = sdk;

function host(answer = () => true) {
  const listeners = new Set(); const sent = [];
  const emit = value => { for (const listener of listeners) listener({ version: 1, epoch: 'document', ...value }); };
  const client = createDesktopClient({ protocol: { major: 1, minor: 0 }, epoch: 'document', assetBase: 'https://netwiv.localhost/',
    subscribe(listener) { listeners.add(listener); return () => listeners.delete(listener); },
    postMessage(json) {
      const request = JSON.parse(json); sent.push(request);
      if (request.type === 'invoke') queueMicrotask(() => {
        try { emit({ type: 'result', id: request.id, ok: true, value: answer(request) }); }
        catch { emit({ type: 'result', id: request.id, ok: false, error: { code: 'permission_denied', message: 'Denied' } }); }
      });
    } });
  return { client, sent, emit };
}

test('explicit prefix factories describe only the existing statically registered portable endpoints', () => {
  const files = new Map();
  const current = host();
  const registrations = [
    ['PortablePlugins.cs', 'FileSystemPlugin', createFileSystemClient], ['PortablePlugins.cs', 'HttpPlugin', createHttpClient],
    ['PortablePlugins.cs', 'ProcessPlugin', createProcessClient], ['PortablePlugins.cs', 'JsonStorePlugin', createJsonStoreClient],
    ['PortablePlugins.cs', 'SqlitePlugin', createSqliteClient], ['PortablePlugins.cs', 'UtilityPlugin', createUtilityClient],
    ['PortablePlugins.cs', 'OpenerPlugin', createOpenerClient], ['FileHandlePlugin.cs', 'FileHandlePlugin', createFileHandleClient],
    ['SharedStorePlugin.cs', 'SharedStorePlugin', createSharedStoreClient], ['WebSocketPlugin.cs', 'WebSocketPlugin', createWebSocketClient],
    ['FileTransferPlugin.cs', 'FileTransferPlugin', createFileTransferClient],
  ];
  for (const [file, name, factory] of registrations) {
    if (!files.has(file)) files.set(file, readFileSync(new URL(`../../src/NetWiv.Desktop.Extensions/${file}`, import.meta.url), 'utf8'));
    const declaration = files.get(file).split(`public sealed class ${name}`)[1].split('public sealed class ')[0];
    const native = [...new Set([...declaration.matchAll(/Id \+ "\.([^"]+)"/g)].map(match => `host.chosen.${match[1]}`))].sort();
    const api = factory(current.client, 'host.chosen');
    assert.deepEqual(Object.values(api.endpoints).map(endpoint => endpoint.id).sort(), native, name);
    assert.ok(Object.isFrozen(api.endpoints));
    for (const prefix of [undefined, '', 'guest/root', ' spaces ', 'a'.repeat(129)]) assert.throws(() => factory(current.client, prefix), { code: 'invalid_args' });
  }
  assert.equal(current.sent.length, 0); // Factories neither grant access nor make discovery calls.
  current.client.dispose();
});

test('text files use raw IPC bytes across decoder boundaries and omit absent options', async () => {
  const current = host(); const files = createFileSystemClient(current.client, 'workspace');
  await files.writeText('text', '한');
  assert.deepEqual(current.sent[0].args, { path: 'text', data: '7ZWc' });
  for (const [encoding, chunks, expected] of [[undefined, ['7Q==', 'lZw='], '한'], ['utf-16le', ['QQ==', 'AA=='], 'A']]) {
    const result = files.readText('text', { encoding });
    const request = current.sent.at(-1);
    assert.equal(request.endpoint, 'workspace.read');
    assert.deepEqual(request.args, { path: 'text' });
    chunks.forEach((data, i) => current.emit({ type: 'stream-item', id: request.id, sequence: String(i), encoding: 'base64', data }));
    current.emit({ type: 'stream-end', id: request.id, sequence: String(chunks.length), ok: true });
    assert.equal(await result, expected);
  }
  current.client.dispose();
});

test('filesystem payloads preserve relative scope, binary read, enum flags and decimal lengths', async () => {
  const current = host(); const files = createFileSystemClient(current.client, 'workspace');
  await files.write('sub/file', new Uint8Array([0, 128, 255]));
  await files.move('sub/file', 'new', true); await files.copy('new', 'other'); await files.copyTree('dir', 'copy');
  await files.truncate('new', 9223372036854775807n); await files.list(); await files.stat('new'); await files.lstat('new');
  await files.size('dir', true); await files.listTree(); await files.mkdir('empty'); await files.deleteFile('other');
  await files.deleteDirectory('empty'); await files.removeTree('copy');
  assert.deepEqual(current.sent[0].args, { path: 'sub/file', data: 'AID/' });
  assert.deepEqual(current.sent[1].args, { source: 'sub/file', destination: 'new', overwrite: true });
  assert.equal(current.sent[4].args.length, '9223372036854775807');
  const read = files.read('new', { bufferSize: 1 }); const request = current.sent.at(-1); const next = read.next();
  current.emit({ type: 'stream-item', id: request.id, sequence: '0', encoding: 'base64', data: 'AID/' });
  assert.deepEqual((await next).value, new Uint8Array([0, 128, 255])); await read.return();
  const watch = files.watch('.', true); const watching = current.sent.at(-1); const changed = watch.next();
  current.emit({ type: 'stream-item', id: watching.id, sequence: '0', value: { kind: FileChangeKind.Renamed, path: 'new', previousPath: 'old' } });
  assert.deepEqual((await changed).value, { kind: 8, path: 'new', previousPath: 'old' }); await watch.return();
  assert.equal(current.sent.at(-1).type, 'cancel');
  assert.ok(current.sent.every(request => request.type !== 'upload' && !Object.hasOwn(request.args ?? {}, 'root')));
  current.client.dispose();
});

test('file handles use native numeric mode/access/seek and share exactly one close completion', async () => {
  const current = host(request => request.endpoint.endsWith('.open') ? { token: 'opaque-file' }
    : request.endpoint.endsWith('.read') ? 'AQID' : request.endpoint.endsWith('.length') || request.endpoint.endsWith('.seek') ? '9223372036854775807' : true);
  const files = createFileHandleClient(current.client, 'handles');
  const handle = await files.open('file', { mode: ExtensionFileMode.OpenOrCreate, access: ExtensionFileAccess.ReadWrite });
  assert.deepEqual(current.sent[0].args, { path: 'file', mode: 4, access: 3 });
  assert.deepEqual(await handle.read(3), new Uint8Array([1, 2, 3])); await handle.write(new Uint8Array([255]));
  assert.equal(await handle.seek(-1n, ExtensionSeekOrigin.End), '9223372036854775807');
  assert.deepEqual(current.sent.at(-1).args, { token: 'opaque-file', offset: '-1', origin: 2 });
  assert.equal(await handle.length(), '9223372036854775807'); await handle.truncate('0'); await handle.flush();
  await assert.rejects(handle.read(65537), { code: 'invalid_args' });
  const first = handle.close(); assert.equal(handle.dispose(), first); await first;
  assert.equal(current.sent.filter(request => request.endpoint === 'handles.close').length, 1);
  await assert.rejects(handle.read(1), { code: 'disposed' }); current.client.dispose();
});

test('HTTP progressive events encode request bytes and propagate terminal failure after partial data', async () => {
  const current = host(); const api = createHttpClient(current.client, 'network');
  const stream = api.send({ method: 'POST', destination: 'https://allowed.invalid/', body: new Uint8Array([1, 2]), headers: { 'X-App': 'synthetic' } }, { bufferSize: 1 });
  const request = current.sent.at(-1);
  assert.deepEqual(request.args, { method: 'POST', destination: 'https://allowed.invalid/', body: 'AQI=', headers: { 'X-App': 'synthetic' } });
  const headers = stream.next();
  current.emit({ type: 'stream-item', id: request.id, sequence: '0', value: { kind: 'headers', status: 404, destination: 'https://allowed.invalid/', headers: {}, data: null } });
  assert.equal((await headers).value.status, 404);
  const body = stream.next(); current.emit({ type: 'stream-item', id: request.id, sequence: '1', value: { kind: 'body', data: 'AP8=' } });
  assert.deepEqual((await body).value, { kind: 'body', data: new Uint8Array([0, 255]) });
  const failure = stream.next(); current.emit({ type: 'stream-end', id: request.id, sequence: '2', ok: false, error: { code: 'endpoint_failed', message: 'Body limit' } });
  await assert.rejects(failure, { code: 'endpoint_failed' });
  const unread = api.send({ method: 'GET', destination: 'https://allowed.invalid/' });
  await unread.return(); assert.equal(current.sent.at(-1).type, 'cancel');
  current.client.dispose();
});

test('process aliases preserve arguments and decode both buffered and streamed binary output', async () => {
  const current = host(() => ({ exitCode: 7, standardOutput: 'AP8=', standardError: 'AQ==' }));
  const process = createProcessClient(current.client, 'tools');
  assert.deepEqual(await process.run('declared', ['space arg', 'literal;']), { exitCode: 7, standardOutput: new Uint8Array([0, 255]), standardError: new Uint8Array([1]) });
  assert.deepEqual(current.sent[0].args, { alias: 'declared', arguments: ['space arg', 'literal;'] });
  const stream = process.output('declared'); const request = current.sent.at(-1);
  const next = stream.next(); current.emit({ type: 'stream-item', id: request.id, sequence: '0', value: { kind: 'stdout', data: 'AA==', exitCode: null } });
  assert.deepEqual((await next).value, { kind: 'stdout', data: new Uint8Array([0]) });
  current.emit({ type: 'stream-item', id: request.id, sequence: '1', value: { kind: 'exit', data: null, exitCode: 7 } });
  for await (const item of stream) { assert.deepEqual(item, { kind: 'exit', exitCode: 7 }); break; }
  assert.equal(current.sent.at(-1).type, 'cancel');
  current.client.dispose();
});

test('JSON and shared stores preserve missing-vs-null, declared aliases and final resource close', async () => {
  const current = host(request => request.endpoint.endsWith('.open') ? { token: 'shared-token' }
    : request.endpoint.endsWith('.get') ? { exists: true, value: null } : request.endpoint.endsWith('.status') ? { dirty: true, saveFailed: false }
    : request.endpoint.endsWith('.load') || request.endpoint.endsWith('.save') && request.endpoint.startsWith('single.') ? { count: '9223372036854775807' } : true);
  const store = createJsonStoreClient(current.client, 'single'); await store.save({ count: '9223372036854775807' });
  assert.equal((await store.load()).count, '9223372036854775807');
  const shared = await createSharedStoreClient(current.client, 'settings').open('host-alias');
  assert.deepEqual(current.sent.at(-1).args, { alias: 'host-alias' });
  assert.deepEqual(await shared.get('nullable'), { exists: true, value: null });
  await shared.set('nullable', null); await shared.delete('old'); await shared.snapshot(); await shared.keys();
  await shared.clear(); await shared.reset(); await shared.save(); assert.equal((await shared.status()).dirty, true);
  const first = shared.close(); assert.equal(shared.dispose(), first); await first;
  assert.throws(() => shared.keys(), { code: 'disposed' }); current.client.dispose();
});

test('SQLite values preserve Int64 decimal strings and map native blob fields in both directions', async () => {
  const current = host(request => request.endpoint.endsWith('.query') ? { rows: [{ id: { kind: 'integer', integer: '9223372036854775807' }, data: { kind: 'blob', blob: 'AP8=' }, empty: { kind: 'null' } }] }
    : request.endpoint.endsWith('.transaction') ? [{ changes: 1, lastInsertRowId: '9223372036854775807' }] : { changes: 1, lastInsertRowId: '9223372036854775807' });
  const db = createSqliteClient(current.client, 'database');
  const rows = await db.query({ sql: 'select ?, ?', parameters: [{ kind: 'integer', integer: '-9223372036854775808' }, { kind: 'blob', blob: new Uint8Array([0, 255]) }] });
  assert.deepEqual(current.sent[0].args.parameters, [{ kind: 'integer', integer: '-9223372036854775808' }, { kind: 'blob', blob: 'AP8=' }]);
  assert.equal(rows[0].id.integer, '9223372036854775807'); assert.deepEqual(rows[0].data.blob, new Uint8Array([0, 255]));
  assert.equal((await db.execute({ sql: 'insert' })).lastInsertRowId, '9223372036854775807');
  assert.equal((await db.transaction([{ sql: 'insert' }]))[0].lastInsertRowId, '9223372036854775807');
  for (const invalid of [0, '01', '-0', '9223372036854775808', '-9223372036854775809']) assert.throws(() => extensionInt64(invalid), { code: 'invalid_args' });
  assert.equal(extensionInt64(-9223372036854775808n), '-9223372036854775808'); current.client.dispose();
});

test('socket receive cleanup closes native token before cancelling even an unread iterator', async () => {
  const current = host(request => request.endpoint.endsWith('.connect') ? { token: 'socket-token' } : true);
  const socket = await createWebSocketClient(current.client, 'sockets').connect('wss://allowed.invalid/');
  await socket.send(new Uint8Array([0, 255]), true);
  assert.deepEqual(current.sent.at(-1).args, { token: 'socket-token', data: 'AP8=', text: true });
  const receive = socket.receive({ bufferSize: 1 });
  assert.throws(() => socket.receive(), { code: 'busy' });
  await receive.return(); await socket.close();
  const close = current.sent.findIndex(request => request.endpoint === 'sockets.close');
  const cancel = current.sent.findIndex(request => request.type === 'cancel');
  assert.ok(close >= 0 && cancel > close); assert.equal(current.sent.filter(request => request.endpoint === 'sockets.close').length, 1);
  assert.throws(() => socket.send(new Uint8Array()), { code: 'disposed' }); current.client.dispose();
});

test('socket connect authority is released when receive is denied or aborted before native admission', async () => {
  for (const mode of ['denied', 'pre-aborted', 'admission-cancelled', 'unread-cancelled']) {
    let connected = false;
    const current = host(request => {
      if (request.endpoint.endsWith('.connect')) { connected = true; return { token: 'connected-token' }; }
      if (request.endpoint.endsWith('.close')) { connected = false; return true; }
      return true;
    });
    const socket = await createWebSocketClient(current.client, 'sockets').connect('wss://allowed.invalid/');
    assert.equal(connected, true);
    const abort = new AbortController();
    if (mode === 'pre-aborted') {
      abort.abort();
      assert.throws(() => socket.receive({ signal: abort.signal }), { code: 'cancelled' });
      assert.equal(current.sent.filter(request => request.endpoint === 'sockets.receive').length, 0);
    } else {
      const receiver = socket.receive({ signal: abort.signal });
      const request = current.sent.at(-1);
      const next = mode === 'unread-cancelled' ? undefined : receiver.next();
      if (mode === 'denied') current.emit({ type: 'stream-end', id: request.id, sequence: '0', ok: false,
        error: { code: 'permission_denied', message: 'Receive was not admitted' } });
      else abort.abort();
      if (next) await assert.rejects(next, { code: mode === 'denied' ? 'permission_denied' : 'cancelled' });
      else assert.equal(current.sent.at(-1).endpoint, 'sockets.close', 'An unread abort must initiate close without next().');
    }
    await socket.close(); await socket.dispose();
    assert.equal(connected, false, `${mode} kept connected authority after receive failure`);
    assert.equal(current.sent.filter(request => request.endpoint === 'sockets.close').length, 1, mode);
    current.client.dispose();
  }
});

test('only successful native socket receiver completion suppresses an unnecessary close call', async () => {
  const current = host(request => request.endpoint.endsWith('.connect') ? { token: 'socket-token' } : true);
  const socket = await createWebSocketClient(current.client, 'sockets').connect('wss://allowed.invalid/');
  const receiver = socket.receive(); const request = current.sent.at(-1); const next = receiver.next();
  current.emit({ type: 'stream-end', id: request.id, sequence: '0', ok: true });
  assert.equal((await next).done, true); await socket.close();
  assert.equal(current.sent.filter(request => request.endpoint === 'sockets.close').length, 0);
  current.client.dispose();
});

test('socket automatic cleanup never hides a denied close result behind wrapper completion', async () => {
  const current = host(request => {
    if (request.endpoint.endsWith('.connect')) return { token: 'socket-token' };
    throw new Error('No close grant');
  });
  const socket = await createWebSocketClient(current.client, 'sockets').connect('wss://allowed.invalid/');
  const receiver = socket.receive(); const request = current.sent.at(-1); const next = receiver.next();
  current.emit({ type: 'stream-end', id: request.id, sequence: '0', ok: false, error: { code: 'permission_denied', message: 'No receive grant' } });
  await assert.rejects(next, { code: 'permission_denied' });
  const close = socket.close(); assert.equal(socket.dispose(), close);
  await assert.rejects(close, { code: 'permission_denied' });
  assert.equal(current.sent.filter(request => request.endpoint === 'sockets.close').length, 1);
  current.client.dispose();
});

test('scoped file transfer upload uses progress stream rather than inventing a guest upload endpoint', async () => {
  const current = host(); const transfer = createFileTransferClient(current.client, 'transfer');
  for (const operation of ['upload', 'download']) {
    const stream = transfer[operation]({ path: 'scoped.bin', destination: 'https://allowed.invalid/' }); const request = current.sent.at(-1);
    assert.equal(request.type, 'stream'); assert.equal(request.args.method, 'POST'); assert.equal(request.args.path, 'scoped.bin');
    const next = stream.next(); const progress = { kind: 'progress', transferred: '9223372036854775807', total: null, attempt: 2, status: null, destination: null };
    current.emit({ type: 'stream-item', id: request.id, sequence: '0', value: progress });
    assert.deepEqual((await next).value, progress); await stream.return();
  }
  current.client.dispose();
});

test('utility/opener contracts expose only host supplied environment, CLI, log and submission receipts', async () => {
  const current = host(request => request.endpoint.endsWith('.reveal') ? { submitted: true, selectionRequested: false } : true);
  const utility = createUtilityClient(current.client, 'runtime'); const opener = createOpenerClient(current.client, 'opener');
  await utility.environment(); await utility.arguments(); await utility.log(ExtensionLogLevel.Warning, 'app', 'Synthetic');
  assert.deepEqual(current.sent.at(-1).args, { level: 3, category: 'app', message: 'Synthetic' });
  await opener.uri('mailto:synthetic@example.invalid'); await opener.file('scoped.bin');
  assert.deepEqual(await opener.reveal('scoped.bin'), { submitted: true, selectionRequested: false });
  const abort = new AbortController(); abort.abort(); const count = current.sent.length;
  await assert.rejects(utility.environment({ signal: abort.signal }), { code: 'cancelled' }); assert.equal(current.sent.length, count);
  current.client.dispose();
});

test('denial, navigation, invalid bytes and early loop break remain visible without granting permissions', async () => {
  const denied = host(() => { throw new Error(); });
  await assert.rejects(createOpenerClient(denied.client, 'opener').file('not-granted'), { code: 'permission_denied' }); denied.client.dispose();
  const current = host(); const api = createHttpClient(current.client, 'http');
  const stream = api.send({ method: 'GET', destination: 'https://allowed.invalid/' }); const request = current.sent.at(-1);
  current.emit({ type: 'stream-item', id: request.id, sequence: '0', value: { kind: 'body', data: 'AQ==' } });
  for await (const item of stream) { assert.deepEqual(item.data, new Uint8Array([1])); break; }
  assert.equal(current.sent.at(-1).type, 'cancel');
  const invalid = api.send({ method: 'GET', destination: 'https://allowed.invalid/' }); const bad = current.sent.at(-1); const pending = invalid.next();
  current.emit({ type: 'stream-item', id: bad.id, sequence: '0', value: { kind: 'body', data: 'not base64' } });
  await assert.rejects(pending, { code: 'protocol_error' }); assert.equal(current.sent.at(-1).type, 'cancel');
  const navigating = api.send({ method: 'GET', destination: 'https://allowed.invalid/' }); const waiting = navigating.next();
  current.emit({ type: 'closed' }); await assert.rejects(waiting, { code: 'document_closed' }); current.client.dispose();
});
