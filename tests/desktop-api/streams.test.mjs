import assert from 'node:assert/strict';
import test from 'node:test';
import { createDesktopClient, defineStreamEndpoint, defineBinaryEndpoint } from '../../packages/desktop-api/lib/index.js';

const endpoint = defineStreamEndpoint('items');
function host(options = {}) {
  const listeners = new Set();
  const sent = [];
  const bridge = { protocol: { major: 1, minor: 0 }, epoch: 'stream-document', assetBase: 'netwiv://app/',
    postMessage(json) { sent.push(JSON.parse(json)); },
    subscribe(listener) { listeners.add(listener); return () => listeners.delete(listener); } };
  const client = createDesktopClient(bridge, options);
  const receive = message => { for (const listener of [...listeners]) listener(message); };
  const frame = (type, sequence, fields = {}, request = sent[0]) => receive({ type, sequence: String(sequence), version: 1,
    epoch: bridge.epoch, id: request.id, ...fields });
  return { bridge, client, listeners, sent, receive, frame };
}

test('stream admits bounded window eagerly and returns credit only on consumption', async () => {
  const h = host(); const stream = h.client.stream(endpoint, null, { bufferSize: 2 });
  assert.equal(h.sent[0].type, 'stream'); assert.equal(h.sent[0].credits, 2);
  h.frame('stream-item', 0, { value: 'first' }); h.frame('stream-item', 1, { value: 'second' });
  assert.equal(h.sent.length, 1);
  assert.deepEqual(await stream.next(), { done: false, value: 'first' });
  assert.deepEqual(h.sent[1], { type: 'credit', version: 1, id: h.sent[0].id, epoch: h.bridge.epoch, sequence: '0' });
  h.frame('stream-end', 2, { ok: true });
  assert.deepEqual(await stream.next(), { done: false, value: 'second' });
  assert.equal(h.sent.length, 2, 'Buffered EOF items do not credit a closed native stream.');
  assert.deepEqual(await stream.next(), { done: true, value: undefined });
  h.client.dispose();
});

test('one pending reader is supported; direct delivery returns one credit', async () => {
  const h = host(); const stream = h.client.stream(endpoint, null);
  const waiting = stream.next(); await assert.rejects(stream.next(), { code: 'busy' });
  h.frame('stream-item', 0, { value: 5 });
  assert.deepEqual(await waiting, { done: false, value: 5 });
  assert.equal(h.sent[1].sequence, '0');
  h.frame('stream-end', 1, { ok: true });
  assert.equal((await stream.next()).done, true);
  h.client.dispose();
});

test('stream gap duplicate terminal mismatch and exceeded window fail and cancel', async () => {
  for (const kind of ['gap', 'duplicate', 'terminal', 'window']) {
    const h = host(); const stream = h.client.stream(endpoint, null, { bufferSize: 1 });
    if (kind === 'gap') h.frame('stream-item', 1, { value: 1 });
    if (kind === 'duplicate') { h.frame('stream-item', 0, { value: 1 }); h.frame('stream-item', 0, { value: 1 }); }
    if (kind === 'terminal') h.frame('stream-end', 1, { ok: true });
    if (kind === 'window') { h.frame('stream-item', 0, { value: 1 }); h.frame('stream-item', 1, { value: 2 }); }
    await assert.rejects(stream.next(), { code: 'protocol_error' });
    assert.equal(h.sent.at(-1).type, 'cancel'); h.client.dispose();
  }
});

test('malformed and oversized stream items and terminals fail explicitly', async () => {
  for (const frame of [{ type: 'stream-item' }, { type: 'stream-item', value: '한'.repeat(90000) },
    { type: 'stream-end', ok: 'true' }, { type: 'stream-end', ok: false, error: {} }]) {
    const h = host(); const stream = h.client.stream(endpoint, null);
    h.frame(frame.type, 0, frame);
    await assert.rejects(stream.next(), { code: 'protocol_error' }); h.client.dispose();
  }
});

test('native stream error retains its code and releases admission slot', async () => {
  const h = host({ maxInFlight: 1 }); const stream = h.client.stream(endpoint, null);
  assert.throws(() => h.client.stream(endpoint, null), { code: 'busy' });
  h.frame('stream-end', 0, { ok: false, error: { code: 'permission_denied', message: 'Denied.' } });
  await assert.rejects(stream.next(), { code: 'permission_denied', message: 'Denied.' });
  const next = h.client.stream(endpoint, null); await next.return(); h.client.dispose();
});

test('stale epoch and forged ID cannot complete a stream', async () => {
  const h = host(); const stream = h.client.stream(endpoint, null); const read = stream.next();
  h.frame('stream-item', 0, { value: 'stale', epoch: 'stale' });
  h.frame('stream-item', 0, { value: 'forged', id: 'forged' });
  assert.equal(h.sent.length, 1);
  h.frame('stream-item', 0, { value: 'current' }); assert.equal((await read).value, 'current');
  await stream.return(); h.client.dispose();
});

test('return resolves a waiting reader, drops queued data and sends cancel once', async () => {
  const h = host(); const stream = h.client.stream(endpoint, null); const read = stream.next();
  assert.deepEqual(await stream.return(), { done: true, value: undefined });
  assert.deepEqual(await read, { done: true, value: undefined });
  assert.equal(h.sent.at(-1).type, 'cancel');
  await stream.return(); assert.equal(h.sent.length, 2);
  assert.equal((await stream.next()).done, true); h.client.dispose();
});

test('reader throw cancels the host and rejects its pending read', async () => {
  const h = host(); const stream = h.client.stream(endpoint, null); const read = stream.next();
  const readerError = new Error('reader failed');
  await assert.rejects(stream.throw(readerError), error => error === readerError);
  await assert.rejects(read, { code: 'cancelled' });
  assert.equal(h.sent.at(-1).type, 'cancel'); h.client.dispose();
});

test('AbortSignal terminates a waiting reader without awaiting noncooperative producer', async () => {
  const h = host(); const controller = new AbortController();
  const stream = h.client.stream(endpoint, null, { signal: controller.signal }); const read = stream.next();
  controller.abort(); await assert.rejects(read, { code: 'cancelled' });
  assert.equal(h.sent.at(-1).type, 'cancel');
  assert.throws(() => h.client.stream(endpoint, null, { signal: controller.signal }), { code: 'cancelled' });
  h.client.dispose();
});

test('breaking async iteration cancels the subscription', async () => {
  const h = host(); const stream = h.client.stream(endpoint, null);
  h.frame('stream-item', 0, { value: 1 });
  for await (const item of stream) { assert.equal(item, 1); break; }
  assert.equal(h.sent.at(-1).type, 'cancel'); h.client.dispose();
});

test('binary uses explicit canonical base64 and bounded Uint8Array chunks', async () => {
  const h = host(); const stream = h.client.binary(defineBinaryEndpoint('binary'), null);
  const bytes = Uint8Array.from({ length: 49152 }, (_, index) => index % 251);
  h.frame('stream-item', 0, { encoding: 'base64', data: Buffer.from(bytes).toString('base64') });
  assert.deepEqual((await stream.next()).value, bytes);
  h.frame('stream-end', 1, { ok: true }); assert.equal((await stream.next()).done, true); h.client.dispose();
});

test('native bytes negotiate independently of credits and retain the standard chunk bounds', async () => {
  const h = host();
  const stream = h.client.binary(defineBinaryEndpoint('binary'), null);
  assert.equal(h.sent[0].binaryBytes, true);
  const bytes = new Uint8Array(49152).fill(19);
  h.frame('stream-item', 0, { encoding: 'bytes', data: bytes });
  assert.equal(h.sent.length, 1);
  assert.deepEqual((await stream.next()).value, bytes);
  assert.equal(h.sent.at(-1).type, 'credit');
  h.client.dispose();
  for (const data of [[], 'AA==', new Uint8Array(), new Uint8Array(49153), new Uint16Array(1)]) {
    const x = host(); const s = x.client.binary(defineBinaryEndpoint('binary'), null);
    x.frame('stream-item', 0, { encoding: 'bytes', data });
    await assert.rejects(s.next(), { code: 'protocol_error' });
    x.client.dispose();
  }
});

test('binary rejects noncanonical invalid oversized or array payloads', async () => {
  for (const payload of [{ encoding: 'base64', data: 'Zh==' }, { encoding: 'base64', data: '***' },
    { encoding: 'base64', data: '' }, { encoding: 'base64', data: 'a'.repeat(65540) }, { value: [1, 2] }]) {
    const h = host(); const stream = h.client.binary(defineBinaryEndpoint('binary'), null);
    h.frame('stream-item', 0, payload); await assert.rejects(stream.next(), { code: 'protocol_error' }); h.client.dispose();
  }
});

test('direct base64 decoder and legacy fallback preserve bytes with strict padding', async () => {
  const descriptor = Object.getOwnPropertyDescriptor(Uint8Array, 'fromBase64');
  let direct = 0;
  try {
    for (const modern of [true, false]) {
      Object.defineProperty(Uint8Array, 'fromBase64', { configurable: true, value: modern ? (data, options) => {
        direct++; assert.deepEqual(options, { lastChunkHandling: 'strict' }); return new Uint8Array(Buffer.from(data, 'base64'));
      } : undefined });
      for (const data of ['A===', 'A=AA', 'AA=A', '=A==', 'AA/=', 'A/==', 'AA A', 'AAAA\n', 'AA\n=', 'Zg=', 'Zg']) {
        const h = host(); const stream = h.client.binary(defineBinaryEndpoint('binary'), null);
        h.frame('stream-item', 0, { encoding: 'base64', data });
        await assert.rejects(stream.next(), { code: 'protocol_error' }); h.client.dispose();
      }
      for (const data of ['AAH/', 'Zg==', 'Zm8=']) {
        const h = host(); const stream = h.client.binary(defineBinaryEndpoint('binary'), null);
        h.frame('stream-item', 0, { encoding: 'base64', data });
        assert.deepEqual((await stream.next()).value, new Uint8Array(Buffer.from(data, 'base64')));
        await stream.return(); h.client.dispose();
      }
    }
    assert.equal(direct, 3);
  } finally {
    if (descriptor) Object.defineProperty(Uint8Array, 'fromBase64', descriptor);
    else delete Uint8Array.fromBase64;
  }
});

test('transport failure during credit rejects direct and buffered readers', async () => {
  for (const direct of [true, false]) {
    const h = host(); const stream = h.client.stream(endpoint, null);
    let pending;
    if (direct) pending = stream.next();
    else h.frame('stream-item', 0, { value: 1 });
    h.bridge.postMessage = () => { throw new Error('closed'); };
    if (direct) h.frame('stream-item', 0, { value: 1 });
    else pending = stream.next();
    await assert.rejects(pending, { code: 'transport_error' }); assert.equal(h.listeners.size, 0);
  }
});

test('open transport failure, native close and dispose terminate streams', async () => {
  for (const mode of ['send', 'close', 'dispose']) {
    const h = host(); if (mode === 'send') h.bridge.postMessage = () => { throw new Error('closed'); };
    const stream = h.client.stream(endpoint, null); const read = stream.next();
    if (mode === 'close') h.receive({ type: 'closed', version: 1, epoch: h.bridge.epoch });
    if (mode === 'dispose') h.client.dispose();
    await assert.rejects(read, { code: mode === 'send' ? 'transport_error' : mode === 'close' ? 'document_closed' : 'disposed' });
    assert.equal(h.listeners.size, 0);
  }
});

test('stream validates endpoint kind, argument JSON and options before sending', () => {
  const h = host();
  for (const bufferSize of [0, 33, NaN, 1.5]) assert.throws(() => h.client.stream(endpoint, null, { bufferSize }), { code: 'invalid_options' });
  assert.throws(() => h.client.stream({ ...endpoint, kind: 'binary' }, null), { code: 'invalid_endpoint_kind' });
  assert.throws(() => h.client.binary(endpoint, null), { code: 'invalid_endpoint_kind' });
  assert.throws(() => h.client.stream(endpoint, BigInt(1)), { code: 'invalid_args' });
  const getter = Object.defineProperty({}, 'value', { enumerable: true, get() { throw new Error('getter'); } });
  assert.throws(() => h.client.stream(endpoint, getter), { code: 'invalid_args' });
  assert.equal(h.sent.length, 0); h.client.dispose();
});
