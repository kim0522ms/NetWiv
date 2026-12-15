import assert from 'node:assert/strict';
import test from 'node:test';
import { connectDesktopClient, createDesktopClient, defineEndpoint, DesktopError } from '../../packages/desktop-api/lib/index.js';

const endpoint = defineEndpoint('app.echo');
function host({ maxInFlight, ...options } = {}) {
  const listeners = new Set();
  const sent = [];
  const bridge = {
    protocol: { major: 1, minor: 0 }, epoch: 'document-1', assetBase: 'netwiv://app/',
    postMessage(json) { sent.push(JSON.parse(json)); },
    subscribe(listener) { listeners.add(listener); return () => listeners.delete(listener); },
    ...options,
  };
  const client = createDesktopClient(bridge, { maxInFlight });
  const receive = message => { for (const listener of [...listeners]) listener(message); };
  const result = (value, request = sent.at(-1)) => receive({ type: 'result', version: 1,
    epoch: bridge.epoch, id: request.id, ok: true, value });
  return { bridge, sent, listeners, client, receive, result };
}

function browser(t) {
  const target = new EventTarget();
  const saved = ['addEventListener', 'removeEventListener', '__NETWIV_DESKTOP__'].map(name =>
    [name, Object.getOwnPropertyDescriptor(globalThis, name)]);
  const registrations = new Set();
  globalThis.addEventListener = (type, listener) => { registrations.add(listener); target.addEventListener(type, listener); };
  globalThis.removeEventListener = (type, listener) => { registrations.delete(listener); target.removeEventListener(type, listener); };
  delete globalThis.__NETWIV_DESKTOP__;
  t.after(() => {
    for (const [name, descriptor] of saved) {
      if (descriptor) Object.defineProperty(globalThis, name, descriptor);
      else delete globalThis[name];
    }
  });
  return { target, registrations };
}

test('connect fails outside a browser without waiting for an event', async () => {
  await assert.rejects(connectDesktopClient(), { code: 'unavailable' });
});

test('connect waits asynchronous activation; forged readiness does not resolve it', async t => {
  const b = browser(t);
  const connection = connectDesktopClient({ timeoutMs: 1000 });
  b.target.dispatchEvent(new Event('netwiv:desktop-ready'));
  assert.equal(b.registrations.size, 2, 'Both activation and pagehide handlers must remain installed.');
  const h = host();
  globalThis.__NETWIV_DESKTOP__ = h.bridge;
  b.target.dispatchEvent(new Event('netwiv:desktop-ready'));
  const client = await connection;
  const result = client.invoke(endpoint, null);
  h.result('ready'); assert.equal(await result, 'ready');
  assert.equal(b.registrations.size, 0);
  client.dispose(); h.client.dispose();
});

test('connect checks an already active bridge and rechecks after subscribing', async t => {
  const b = browser(t);
  const h = host();
  const originalAdd = globalThis.addEventListener;
  globalThis.addEventListener = (type, listener) => {
    originalAdd(type, listener);
    globalThis.__NETWIV_DESKTOP__ = h.bridge;
  };
  const raced = await connectDesktopClient({ timeoutMs: 1000 });
  assert.equal(b.registrations.size, 0);
  const immediate = await connectDesktopClient();
  raced.dispose(); immediate.dispose(); h.client.dispose();
});

test('connect waits for replacement of an inactive BFCache bridge', async t => {
  const b = browser(t);
  const stale = host({ active: false });
  globalThis.__NETWIV_DESKTOP__ = stale.bridge;
  const connection = connectDesktopClient({ timeoutMs: 1000 });
  b.target.dispatchEvent(new Event('netwiv:desktop-ready'));
  assert.equal(b.registrations.size, 2, 'Both activation and pagehide handlers must remain installed.');
  const fresh = host();
  globalThis.__NETWIV_DESKTOP__ = fresh.bridge;
  b.target.dispatchEvent(new Event('netwiv:desktop-ready'));
  const client = await connection;
  assert.equal(b.registrations.size, 0);
  client.dispose(); fresh.client.dispose(); stale.client.dispose();
});

test('connection timeout and cancellation clean event registrations', async t => {
  const b = browser(t);
  t.mock.timers.enable({ apis: ['setTimeout'] });
  const expired = connectDesktopClient({ timeoutMs: 1000 });
  t.mock.timers.tick(999);
  assert.equal(b.registrations.size, 2);
  t.mock.timers.tick(1);
  await assert.rejects(expired, { code: 'unavailable' });
  assert.equal(b.registrations.size, 0);
  const immediate = connectDesktopClient({ timeoutMs: 0 });
  t.mock.timers.tick(0);
  await assert.rejects(immediate, { code: 'unavailable' });
  assert.equal(b.registrations.size, 0);
  const controller = new AbortController();
  const pending = connectDesktopClient({ signal: controller.signal });
  controller.abort();
  await assert.rejects(pending, { code: 'cancelled' });
  await assert.rejects(connectDesktopClient({ signal: controller.signal }), { code: 'cancelled' });
  assert.equal(b.registrations.size, 0);
});

test('pagehide terminates activation wait', async t => {
  const b = browser(t);
  const pending = connectDesktopClient();
  b.target.dispatchEvent(new Event('pagehide'));
  await assert.rejects(pending, { code: 'document_closed' });
  assert.equal(b.registrations.size, 0);
});

test('connection rejects unsupported activated protocol and invalid options', async t => {
  const b = browser(t);
  for (const timeoutMs of [-1, NaN, Infinity, 2147483648]) {
    await assert.rejects(connectDesktopClient({ timeoutMs }), { code: 'invalid_options' });
  }
  await assert.rejects(connectDesktopClient({ maxInFlight: 0 }), { code: 'invalid_options' });
  const pending = connectDesktopClient();
  globalThis.__NETWIV_DESKTOP__ = host({ protocol: { major: 2, minor: 0 } }).bridge;
  b.target.dispatchEvent(new Event('netwiv:desktop-ready'));
  await assert.rejects(pending, { code: 'protocol_mismatch' });
  await assert.rejects(connectDesktopClient(), { code: 'protocol_mismatch' });
  assert.equal(b.registrations.size, 0);
});

test('module imports without browser; unavailable calls reject predictably', async () => {
  const client = createDesktopClient();
  await assert.rejects(client.invoke(endpoint, null), { name: 'DesktopError', code: 'unavailable' });
  client.dispose();
});

test('typed endpoint sends independent JSON wire envelope and receives a result', async () => {
  const h = host();
  const promise = h.client.invoke(endpoint, { text: 'Hello', count: '9223372036854775807' });
  assert.deepEqual(h.sent[0], { type: 'invoke', version: 1, id: h.sent[0].id, endpoint: 'app.echo',
    args: { text: 'Hello', count: '9223372036854775807' }, epoch: 'document-1' });
  assert.equal(typeof h.sent[0].id, 'string');
  assert.equal(h.client.assetBase, 'netwiv://app/');
  h.result({ text: 'Hello' });
  assert.deepEqual(await promise, { text: 'Hello' });
  h.client.dispose();
  assert.equal(h.listeners.size, 0);
});

test('multiple clients have independent request IDs even on the same document', async () => {
  const h = host();
  const second = createDesktopClient(h.bridge);
  const firstCall = h.client.invoke(endpoint, null);
  const secondCall = second.invoke(endpoint, null);
  assert.notEqual(h.sent[0].id, h.sent[1].id);
  h.result('first', h.sent[0]);
  h.result('second', h.sent[1]);
  assert.equal(await firstCall, 'first');
  assert.equal(await secondCall, 'second');
  h.client.dispose(); second.dispose();
  assert.equal(h.listeners.size, 0);
});

test('custom schemes without secure-context randomUUID use getRandomValues for client IDs', async t => {
  const descriptor = Object.getOwnPropertyDescriptor(globalThis, 'crypto');
  let sequence = 0;
  Object.defineProperty(globalThis, 'crypto', { configurable: true, value: {
    getRandomValues(values) { values[0] = ++sequence; return values; },
  } });
  t.after(() => Object.defineProperty(globalThis, 'crypto', descriptor));
  const h = host(); const second = createDesktopClient(h.bridge);
  const firstResult = h.client.invoke(endpoint, null); const secondResult = second.invoke(endpoint, null);
  assert.notEqual(h.sent[0].id, h.sent[1].id); assert.equal(sequence, 2);
  h.result(null, h.sent[0]); h.result(null, h.sent[1]); await firstResult; await secondResult;
  h.client.dispose(); second.dispose();
});

test('stale, forged-ID and malformed unrelated completions cannot settle a call', async () => {
  const h = host({ maxInFlight: 1 });
  const promise = h.client.invoke(endpoint, null);
  const valid = { type: 'result', version: 1, epoch: h.bridge.epoch, id: h.sent[0].id, ok: true, value: 'valid' };
  for (const frame of [null, 'bad', [], { ...valid, epoch: 'stale' }, { ...valid, version: 2 },
    { ...valid, id: 'forged' }, { ...valid, type: 'unknown' }]) h.receive(frame);
  await assert.rejects(h.client.invoke(endpoint, null), { code: 'busy' });
  assert.equal(h.sent.filter(frame => frame.type === 'invoke').length, 1);
  h.receive(valid);
  assert.equal(await promise, 'valid');
  h.receive({ ...valid, value: 'duplicate' });
  h.client.dispose();
});

test('malformed matching terminal fails the request and frees its slot', async () => {
  const h = host();
  const client = createDesktopClient(h.bridge, { maxInFlight: 1 });
  const promise = client.invoke(endpoint, null);
  h.receive({ type: 'result', version: 1, epoch: h.bridge.epoch, id: h.sent[0].id, ok: true });
  await assert.rejects(promise, { code: 'protocol_error' });
  const next = client.invoke(endpoint, null);
  h.result(null);
  assert.equal(await next, null);
  client.dispose(); h.client.dispose();
});

test('native errors preserve structured code and message', async () => {
  const h = host();
  const promise = h.client.invoke(endpoint, null);
  h.receive({ type: 'result', version: 1, epoch: h.bridge.epoch, id: h.sent[0].id, ok: false,
    error: { code: 'permission_denied', message: 'The endpoint is not allowed.' } });
  await assert.rejects(promise, error => error instanceof DesktopError && error.code === 'permission_denied' &&
    error.message === 'The endpoint is not allowed.');
  h.client.dispose();
});

test('pre-admission abort sends nothing; admitted abort waits host terminal', async () => {
  const h = host({ maxInFlight: 1 });
  const pre = new AbortController(); pre.abort();
  await assert.rejects(h.client.invoke(endpoint, null, { signal: pre.signal }), { code: 'cancelled' });
  assert.equal(h.sent.length, 0);
  const active = new AbortController();
  const promise = h.client.invoke(endpoint, null, { signal: active.signal });
  active.abort();
  assert.deepEqual(h.sent[1], { type: 'cancel', version: 1, id: h.sent[0].id, epoch: h.bridge.epoch });
  await assert.rejects(h.client.invoke(endpoint, null), { code: 'busy' });
  assert.equal(h.sent.filter(frame => frame.type === 'invoke').length, 1);
  h.result('mutation completed', h.sent[0]);
  assert.equal(await promise, 'mutation completed');
  h.client.dispose();
});

test('cooperative cancellation receives one host cancellation terminal', async () => {
  const h = host();
  const controller = new AbortController();
  const promise = h.client.invoke(endpoint, null, { signal: controller.signal });
  controller.abort(); controller.abort();
  assert.equal(h.sent.length, 2);
  h.receive({ type: 'result', version: 1, epoch: h.bridge.epoch, id: h.sent[0].id, ok: false,
    error: { code: 'cancelled', message: 'Cancelled.' } });
  await assert.rejects(promise, { code: 'cancelled' });
  h.client.dispose();
});

test('completed requests remove AbortSignal registrations', async () => {
  const h = host();
  const controller = new AbortController();
  const promise = h.client.invoke(endpoint, null, { signal: controller.signal });
  h.result(null); await promise;
  controller.abort();
  assert.equal(h.sent.length, 1);
  h.client.dispose();
});

test('local admission is bounded and completed slots are reusable', async () => {
  const h = host();
  const client = createDesktopClient(h.bridge, { maxInFlight: 1 });
  const first = client.invoke(endpoint, null);
  await assert.rejects(client.invoke(endpoint, null), { code: 'busy' });
  assert.equal(h.sent.length, 1);
  h.result(null); await first;
  const second = client.invoke(endpoint, null);
  h.result('done'); assert.equal(await second, 'done');
  client.dispose(); h.client.dispose();
});

test('default admission bound is 256', async () => {
  const h = host();
  const requests = Array.from({ length: 256 }, () => h.client.invoke(endpoint, null));
  await assert.rejects(h.client.invoke(endpoint, null), { code: 'busy' });
  h.client.dispose();
  for (const request of requests) await assert.rejects(request, { code: 'disposed' });
  assert.equal(h.sent.filter(frame => frame.type === 'cancel').length, 256);
  assert.equal(h.listeners.size, 0);
});

test('dispose terminates outstanding requests exactly once and unsubscribes', async () => {
  const h = host();
  const first = h.client.invoke(endpoint, null);
  const second = h.client.invoke(endpoint, null);
  h.client.dispose(); h.client.dispose();
  await assert.rejects(first, { code: 'disposed' });
  await assert.rejects(second, { code: 'disposed' });
  await assert.rejects(h.client.invoke(endpoint, null), { code: 'disposed' });
  assert.equal(h.listeners.size, 0);
  assert.equal(h.sent.filter(frame => frame.type === 'cancel').length, 2);
});

test('native close terminates session, stale close is ignored', async () => {
  const h = host();
  const promise = h.client.invoke(endpoint, null);
  h.receive({ type: 'closed', version: 1, epoch: 'stale' });
  assert.equal(h.listeners.size, 1);
  h.receive({ type: 'closed', version: 1, epoch: h.bridge.epoch });
  await assert.rejects(promise, { code: 'document_closed' });
  await assert.rejects(h.client.invoke(endpoint, null), { code: 'document_closed' });
  assert.equal(h.listeners.size, 0);
});

test('synchronous close during subscription releases the registration', async () => {
  let registrations = 0;
  const h = host({ subscribe(listener) {
    registrations++;
    listener({ type: 'closed', version: 1, epoch: 'document-1' });
    return () => registrations--;
  } });
  await assert.rejects(h.client.invoke(endpoint, null), { code: 'document_closed' });
  assert.equal(registrations, 0);
});

test('transport failure terminates all outstanding requests and subscriptions', async () => {
  const h = host();
  const first = h.client.invoke(endpoint, null);
  h.bridge.postMessage = () => { throw new Error('transport closed'); };
  const second = h.client.invoke(endpoint, null);
  await assert.rejects(first, { code: 'transport_error' });
  await assert.rejects(second, { code: 'transport_error' });
  assert.equal(h.listeners.size, 0);
});

test('cancel transport failure terminates pending calls', async () => {
  const h = host();
  const controller = new AbortController();
  const promise = h.client.invoke(endpoint, null, { signal: controller.signal });
  h.bridge.postMessage = () => { throw new Error('transport closed'); };
  controller.abort();
  await assert.rejects(promise, { code: 'transport_error' });
  assert.equal(h.listeners.size, 0);
});

test('disposal still rejects every call if cancellation transport and unsubscribe fail', async () => {
  const h = host();
  const first = h.client.invoke(endpoint, null);
  const second = h.client.invoke(endpoint, null);
  h.bridge.postMessage = () => { throw new Error('transport closed'); };
  h.client.dispose();
  await assert.rejects(first, { code: 'disposed' });
  await assert.rejects(second, { code: 'disposed' });
  assert.equal(h.listeners.size, 0);
  const broken = host({ subscribe() { return () => { throw new Error('unsubscribe failed'); }; } });
  const pending = broken.client.invoke(endpoint, null);
  broken.client.dispose();
  await assert.rejects(pending, { code: 'disposed' });
});

test('abort during transport admission sends one cancellation after the request', async () => {
  const h = host();
  const controller = new AbortController();
  h.bridge.postMessage = json => {
    h.sent.push(JSON.parse(json));
    controller.abort();
  };
  const pending = h.client.invoke(endpoint, null, { signal: controller.signal });
  assert.deepEqual(h.sent.map(frame => frame.type), ['invoke', 'cancel']);
  h.result('accepted', h.sent[0]);
  assert.equal(await pending, 'accepted');
  h.client.dispose();
});

test('protocol mismatch and subscription failure fail before sending', async () => {
  for (const protocol of [{ major: 2, minor: 0 }, { major: 1, minor: 1 }]) {
    const h = host({ protocol });
    await assert.rejects(h.client.invoke(endpoint, null), { code: 'protocol_mismatch' });
    assert.equal(h.sent.length, 0);
  }
  const h = host({ subscribe() { throw new Error('failed'); } });
  await assert.rejects(h.client.invoke(endpoint, null), { code: 'transport_error' });
  for (const options of [{ epoch: 1 }, { epoch: '' }, { assetBase: 1 }, { postMessage: null }, { subscribe: null }]) {
    const invalid = host(options);
    await assert.rejects(invalid.client.invoke(endpoint, null), { code: 'protocol_mismatch' });
  }
});

test('invalid options and endpoint IDs are rejected', async () => {
  const h = host();
  for (const maxInFlight of [0, -1, 257, 1.5, NaN]) assert.throws(() => createDesktopClient(h.bridge, { maxInFlight }), { code: 'invalid_options' });
  for (const id of ['', 'x'.repeat(257), 1, null]) assert.throws(() => defineEndpoint(id), { code: 'invalid_endpoint' });
  await assert.rejects(h.client.invoke({ id: '' }, null), { code: 'invalid_endpoint' });
  await assert.rejects(h.client.invoke({ id: 1 }, null), { code: 'invalid_endpoint' });
  h.client.dispose();
});

test('arguments reject lossy JSON and invalid nesting before sending', async () => {
  const h = host();
  const cyclic = {}; cyclic.self = cyclic;
  let nested = null; for (let index = 0; index < 66; index++) nested = { nested };
  const sparse = []; sparse.length = 2;
  const getter = Object.defineProperty({}, 'value', { enumerable: true, get() { throw new Error('getter'); } });
  for (const args of [undefined, BigInt(1), { n: undefined }, NaN, Infinity, Number.MAX_SAFE_INTEGER + 1,
    new Date(), new Uint8Array(2), new Map(), () => {}, cyclic, nested, sparse, getter]) {
    await assert.rejects(h.client.invoke(endpoint, args), { code: 'invalid_args' });
  }
  assert.equal(h.sent.length, 0);
  h.client.dispose();
});

test('UTF-8 size bound counts multibyte payloads', async () => {
  const h = host();
  await assert.rejects(h.client.invoke(endpoint, '한'.repeat(350000)), { code: 'message_too_large' });
  assert.equal(h.sent.length, 0);
  h.client.dispose();
});

test('synchronous terminal during send cannot lose the pending request', async () => {
  const h = host();
  h.bridge.postMessage = json => {
    const frame = JSON.parse(json);
    h.result('inline', frame);
  };
  assert.equal(await h.client.invoke(endpoint, null), 'inline');
  h.client.dispose();
});
