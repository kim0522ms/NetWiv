import assert from 'node:assert/strict';
import test from 'node:test';
import { createDesktopClient, defineUploadEndpoint, defineUploadStreamEndpoint, defineUploadBinaryEndpoint } from '../../packages/desktop-api/lib/index.js';

const endpoint = defineUploadEndpoint('write');
function host(options = {}) {
  const sent = []; const listeners = new Set();
  let notify;
  // Read the exact frame even if a synchronous transport posted it before the wait.
  async function frame(index, type) {
    if (sent.length <= index) await new Promise(resolve => { notify = resolve; });
    assert.equal(sent.length, index + 1);
    assert.equal(sent[index].type, type);
    return sent[index];
  }
  const bridge = { protocol: { major: 1, minor: 0 }, epoch: 'upload-document', assetBase: 'netwiv://app/',
    subscribe(listener) { listeners.add(listener); return () => listeners.delete(listener); },
    postMessage(json) { sent.push(JSON.parse(json)); notify?.(); notify = undefined; } };
  const client = createDesktopClient(bridge, options);
  const emit = (type, fields = {}, request = sent[0]) => {
    for (const listener of [...listeners]) listener({ type, version: 1, id: request.id, epoch: bridge.epoch, ...fields });
  };
  return { sent, bridge, client, listeners, emit, frame };
}

test('single binary bodies preserve typed array slice boundaries and ArrayBuffer bytes', async () => {
  for (const source of [new Uint8Array([0, 1, 2, 3, 4]).subarray(1, 4), new Uint8Array([1, 2, 3]).buffer]) {
    const h = host();
    const result = h.client.upload(endpoint, {}, source);
    h.emit('upload-ready', { credits: 1 }); assert.equal((await h.frame(1, 'upload-item')).data, 'AQID');
    h.emit('upload-credit', { sequence: '0' }); await h.frame(2, 'upload-end');
    h.emit('result', { ok: true, value: 3 }); assert.equal(await result, 3);
    h.client.dispose();
  }
});

test('upload pulls only after native admission and exactly one chunk per consumed credit', async () => {
  const h = host(); let pulls = 0; let closed = 0;
  const source = { [Symbol.iterator]() { return {
    next() { pulls++; return pulls <= 2 ? { value: Uint8Array.of(pulls), done: false } : { done: true }; },
    return() { closed++; return { done: true }; },
  }; } };
  const result = h.client.upload(endpoint, { path: 'data.bin' }, source);
  assert.equal(h.sent[0].type, 'upload'); assert.equal(pulls, 0);
  h.emit('upload-ready', { credits: 1 }); assert.equal((await h.frame(1, 'upload-item')).data, 'AQ==');
  assert.equal(pulls, 1);
  h.emit('upload-credit', { sequence: '0' }); await h.frame(2, 'upload-item');
  assert.equal(pulls, 2); assert.equal(h.sent.at(-1).sequence, '1');
  h.emit('upload-credit', { sequence: '1' }); await h.frame(3, 'upload-end');
  assert.equal(pulls, 3); assert.equal(h.sent.at(-1).sequence, '2');
  h.emit('result', { ok: true, value: 2 }); assert.equal(await result, 2); assert.equal(closed, 1); h.client.dispose();
});

test('large source items split into bounded chunks without pulling another item early', async () => {
  const h = host(); let pulls = 0;
  const bytes = Uint8Array.from({ length: 150000 }, (_, index) => index % 251);
  const source = { [Symbol.asyncIterator]() { return { async next() { pulls++; return pulls === 1
    ? { value: bytes, done: false } : { done: true }; } }; } };
  const result = h.client.upload(endpoint, null, source);
  h.emit('upload-ready', { credits: 1 });
  const chunks = [];
  for (let index = 0; index < 4; index++) {
    const item = await h.frame(index + 1, 'upload-item');
    assert.equal(item.sequence, String(index));
    const chunk = Buffer.from(item.data, 'base64'); assert.ok(chunk.length <= 49152); chunks.push(chunk);
    assert.equal(pulls, 1); h.emit('upload-credit', { sequence: String(index) });
  }
  await h.frame(5, 'upload-end'); assert.equal(pulls, 2);
  assert.deepEqual(Buffer.concat(chunks), Buffer.from(bytes));
  h.emit('result', { ok: true, value: bytes.length }); assert.equal(await result, bytes.length); h.client.dispose();
});

test('empty source sends EOF sequence zero and no data chunks', async () => {
  const h = host(); const result = h.client.upload(endpoint, null, []);
  h.emit('upload-ready', { credits: 1 }); await h.frame(1, 'upload-end');
  assert.equal(h.sent[1].sequence, '0');
  h.emit('result', { ok: true, value: 0 }); assert.equal(await result, 0); h.client.dispose();
});

test('malformed admission and credit duplicates/gaps terminate and cancel', async () => {
  for (const mode of ['capacity', 'duplicate-ready', 'gap', 'duplicate-credit']) {
    const h = host(); const result = h.client.upload(endpoint, null, [Uint8Array.of(1), Uint8Array.of(2)]);
    if (mode === 'capacity') h.emit('upload-ready', { credits: 2 });
    else {
      h.emit('upload-ready', { credits: 1 }); await h.frame(1, 'upload-item');
      if (mode === 'duplicate-ready') h.emit('upload-ready', { credits: 1 });
      if (mode === 'gap') h.emit('upload-credit', { sequence: '1' });
      if (mode === 'duplicate-credit') { h.emit('upload-credit', { sequence: '0' }); await h.frame(2, 'upload-item'); h.emit('upload-credit', { sequence: '0' }); }
    }
    await assert.rejects(result, { code: 'protocol_error' }); assert.equal(h.sent.at(-1).type, 'cancel'); h.client.dispose();
  }
});

test('invalid byte items and failing source reject with observable structured errors', async () => {
  for (const value of [[], Uint8Array.of(), new Uint16Array(1), 'bytes']) {
    const h = host(); const result = h.client.upload(endpoint, null, [value]);
    h.emit('upload-ready', { credits: 1 }); await assert.rejects(result, { code: 'invalid_args' });
    assert.equal(h.sent.at(-1).type, 'cancel'); h.client.dispose();
  }
  const h = host(); const result = h.client.upload(endpoint, null, { [Symbol.asyncIterator]() {
    return { async next() { throw new Error('source failed'); } }; } });
  h.emit('upload-ready', { credits: 1 }); await assert.rejects(result, { code: 'upload_source_failed' }); h.client.dispose();
});

test('native denial before ready never opens or pulls the byte source', async () => {
  const h = host(); let opened = 0;
  const result = h.client.upload(endpoint, null, { [Symbol.iterator]() { opened++; return [Uint8Array.of(1)].values(); } });
  h.emit('result', { ok: false, error: { code: 'permission_denied', message: 'Denied.' } });
  await assert.rejects(result, { code: 'permission_denied' }); assert.equal(opened, 0); h.client.dispose();
});

test('early native completion closes the source and ignores late credit/source results', async () => {
  const h = host(); let finish, started; let closed = 0;
  const reading = new Promise(resolve => { started = resolve; });
  const pending = new Promise(resolve => { finish = resolve; });
  const source = { [Symbol.asyncIterator]() { return {
    next() { started(); return pending; },
    async return() { closed++; return { done: true }; },
  }; } };
  const result = h.client.upload(endpoint, null, source); h.emit('upload-ready', { credits: 1 }); await reading;
  h.emit('result', { ok: true, value: 7 }); assert.equal(await result, 7); assert.equal(closed, 1);
  finish({ done: false, value: Uint8Array.of(8) }); await pending;
  h.emit('upload-credit', { sequence: '0' });
  assert.equal(h.sent.length, 1, 'No data may be sent after the handler completed.'); h.client.dispose();
});

test('abort while waiting for consumption or producer wakes promptly and returns source once', async () => {
  for (const blocking of [true, false]) {
    const h = host(); const controller = new AbortController(); let closed = 0;
    let started;
    const reading = new Promise(resolve => { started = resolve; });
    const source = { [Symbol.asyncIterator]() { return { next() { started(); return blocking ? new Promise(() => {})
      : Promise.resolve({ done: false, value: Uint8Array.of(1) }); }, async return() { closed++; return { done: true }; } }; } };
    const result = h.client.upload(endpoint, null, source, { signal: controller.signal });
    h.emit('upload-ready', { credits: 1 });
    if (blocking) await reading; else await h.frame(1, 'upload-item');
    controller.abort();
    await assert.rejects(result, { code: 'cancelled' }); assert.equal(closed, 1); assert.equal(h.sent.at(-1).type, 'cancel');
    h.client.dispose();
  }
});

test('native close, disposal and transport failures terminate uploads and release admission', async () => {
  for (const mode of ['close', 'dispose', 'open', 'data']) {
    const h = host(); if (mode === 'open') h.bridge.postMessage = () => { throw new Error('closed'); };
    const result = h.client.upload(endpoint, null, [Uint8Array.of(1)]);
    if (mode === 'close') h.emit('closed');
    if (mode === 'dispose') h.client.dispose();
    if (mode === 'data') { h.bridge.postMessage = () => { throw new Error('closed'); }; h.emit('upload-ready', { credits: 1 }); }
    await assert.rejects(result, { code: mode === 'close' ? 'document_closed' : mode === 'dispose' ? 'disposed' : 'transport_error' });
    assert.equal(h.listeners.size, 0);
  }
});

test('upload validates source, arguments, signal and shared client request admission', async () => {
  const h = host({ maxInFlight: 1 }); const controller = new AbortController(); controller.abort();
  await assert.rejects(h.client.upload(endpoint, null, [], { signal: controller.signal }), { code: 'cancelled' });
  await assert.rejects(h.client.upload(endpoint, null, null), { code: 'invalid_args' });
  await assert.rejects(h.client.upload({ id: 'write', kind: 'stream' }, null, []), { code: 'invalid_endpoint_kind' });
  await assert.rejects(h.client.upload(endpoint, BigInt(1), []), { code: 'invalid_args' });
  const result = h.client.upload(endpoint, null, []);
  await assert.rejects(h.client.upload(endpoint, null, []), { code: 'busy' });
  h.emit('result', { ok: true, value: 0 }); assert.equal(await result, 0); h.client.dispose();
});

test('stale and forged controls cannot activate an upload', async () => {
  const h = host(); let opened = 0;
  const result = h.client.upload(endpoint, null, { [Symbol.iterator]() { opened++; return [].values(); } });
  h.emit('upload-ready', { credits: 1, epoch: 'stale' }); h.emit('upload-ready', { credits: 1, id: 'forged' });
  assert.equal(opened, 0); assert.equal(h.sent.length, 1);
  h.emit('result', { ok: true, value: 0 }); assert.equal(await result, 0); h.client.dispose();
});

test('duplex flow control admits one call and closes both halves on early completion', async () => {
  const h = host({ maxInFlight: 1 });
  let pulled = 0, returned = 0;
  const source = { [Symbol.iterator]() { return {
    next() { pulled++; return { value: Uint8Array.of(pulled), done: false }; },
    return() { returned++; return { done: true }; },
  }; } };
  const stream = h.client.uploadStream(defineUploadStreamEndpoint('sizes'), null, source, { bufferSize: 1 });
  assert.equal(h.sent[0].type, 'duplex'); assert.equal(h.sent[0].credits, 1); assert.equal(pulled, 0);
  await assert.rejects(h.client.upload(endpoint, null, []), { code: 'busy' });
  h.emit('upload-ready', { credits: 1 }); await h.frame(1, 'upload-item');
  assert.equal(pulled, 1);
  h.emit('stream-item', { sequence: '0', value: 'first' });
  assert.equal((await stream.next()).value, 'first'); assert.equal(h.sent.at(-1).type, 'credit');
  assert.equal(pulled, 1);
  h.emit('upload-credit', { sequence: '0' }); await h.frame(3, 'upload-item'); assert.equal(pulled, 2);
  h.emit('stream-end', { sequence: '1', ok: true });
  assert.equal((await stream.next()).done, true); assert.equal(returned, 1);
  h.emit('upload-credit', { sequence: '1' }); assert.equal(pulled, 2);
  const second = h.client.uploadBinary(defineUploadBinaryEndpoint('echo'), null, []);
  await second.return(); h.client.dispose();
  assert.equal(h.sent.filter(m => m.type === 'cancel').length, 1);
});

test('duplex source failure and denial wake readers without an extra cancel or source pull', async () => {
  const h = host(); let opened = 0;
  const source = { [Symbol.iterator]() { opened++; throw Error('bad source'); } };
  const endpoint = defineUploadBinaryEndpoint('echo');
  const denied = h.client.uploadBinary(endpoint, null, source);
  h.emit('stream-end', { sequence: '0', ok: false, error: { code: 'permission_denied', message: 'denied' } });
  await assert.rejects(denied.next(), { code: 'permission_denied' });
  assert.equal(opened, 0);
  const failed = h.client.uploadBinary(endpoint, null, source);
  h.emit('upload-ready', { credits: 1 }, h.sent.at(-1));
  await assert.rejects(failed.next(), { code: 'upload_source_failed' });
  assert.equal(opened, 1);
  h.client.dispose();
  assert.equal(h.sent.filter(m => m.type === 'cancel').length, 1);
});
