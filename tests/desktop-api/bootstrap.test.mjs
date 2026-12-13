import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';
import { connectDesktopClient, createDesktopClient, defineEndpoint, defineStreamEndpoint, defineBinaryEndpoint } from '../../packages/desktop-api/lib/index.js';

// Consume the production script from a functional .NET fixture via stdout.
// Build the Release test project and the SDK before running this integration check.
// An isolated dotnet --artifacts-path build can be selected explicitly:
// node tests/desktop-api/bootstrap.test.mjs --artifacts-path artifacts/protocol-managed
const root = fileURLToPath(new URL('../..', import.meta.url));
const options = process.argv.slice(2);
assert.ok(options.length === 0 || options.length === 2 && options[0] === '--artifacts-path' && options[1],
  'Usage: node tests/desktop-api/bootstrap.test.mjs [--artifacts-path <root>]');
const protocol = options.length === 0
  ? ['run', '--project', path.join(root, 'tests/NetWiv.Desktop.Protocol.Tests'), '-c', 'Release', '--no-build', '--']
  : [path.join(path.resolve(root, options[1]), 'bin/NetWiv.Desktop.Protocol.Tests/release/NetWiv.Desktop.Protocol.Tests.dll')];
function fixture(...args) {
  const result = spawnSync('dotnet', [...protocol, ...args], { cwd: root, encoding: 'utf8', windowsHide: true });
  assert.equal(result.status, 0, `Build the selected Release protocol tests first (${protocol[0]}):\n${result.error ?? ''}\n${result.stdout}\n${result.stderr}`);
  return result.stdout.trim();
}
const bootstrap = fixture('--print-bootstrap', 'https://netwiv.localhost/');
assert.ok(bootstrap.startsWith('(()=>{'));
const customBootstrap = fixture('--print-bootstrap', 'netwiv://app/');
assert.ok(customBootstrap.startsWith('(()=>{'));
const deliveries = JSON.parse(fixture('--print-deliveries'));
assert.equal(deliveries.length, 3);

function document(nonce = 'bootstrap-nonce', activate = true, origin = 'https://netwiv.localhost', immutable = true, script = bootstrap) {
  const events = new EventTarget();
  const sent = [];
  let ready = 0;
  events.addEventListener('netwiv:desktop-ready', () => ready++);
  const context = vm.createContext({ __NETWIV_DOCUMENT_NONCE__: nonce,
    __NETWIV_NATIVE_POST__: json => sent.push(JSON.parse(json)), TextEncoder, Event,
    addEventListener: events.addEventListener.bind(events), removeEventListener: events.removeEventListener.bind(events),
    dispatchEvent: events.dispatchEvent.bind(events) });
  if (origin !== undefined) Object.defineProperty(context, '__NETWIV_DOCUMENT_ORIGIN__', {
    value: origin, configurable: !immutable, writable: !immutable,
  });
  const h = { context, events, sent, get ready() { return ready; },
    get bridge() { return context.__NETWIV_DESKTOP__; }, activate() { vm.runInContext(script, context); } };
  if (activate) h.activate();
  return h;
}

test('production bootstrap refuses stale document nonce activation', () => {
  const h = document('replacement-document');
  assert.equal(h.bridge, undefined);
  assert.equal(h.ready, 0);
  assert.equal(h.sent.length, 0);
});

function forgedReceiver(h, nonce = 'bootstrap-nonce', origin = 'https://netwiv.localhost') {
  const fake = {};
  Object.defineProperties(fake, {
    __NETWIV_DOCUMENT_NONCE__: { value: nonce },
    __NETWIV_DOCUMENT_ORIGIN__: { value: origin },
    __NETWIV_NATIVE_POST__: { value: h.context.__NETWIV_NATIVE_POST__ },
  });
  fake.top = fake;
  h.context.globalThis = fake;
  h.context.window = fake;
  h.context.self = fake;
  return fake;
}

test('production bootstrap rejects a forged immutable globalThis receiver on opaque or stale actual documents', () => {
  for (const [nonce, origin] of [['bootstrap-nonce', 'null'], ['stale-nonce', 'https://netwiv.localhost']]) {
    const h = document(nonce, false, origin);
    const fake = forgedReceiver(h);
    h.activate();
    assert.equal(h.bridge, undefined); assert.equal(fake.__NETWIV_DESKTOP__, undefined);
    assert.equal(h.ready, 0); assert.equal(h.sent.length, 0);
  }
});

test('production bootstrap installs and replaces the actual receiver bridge despite replaced global aliases', () => {
  const h = document('bootstrap-nonce', false);
  const fake = forgedReceiver(h, 'wrong-nonce', 'null');
  h.activate();
  assert.ok(h.bridge); assert.equal(fake.__NETWIV_DESKTOP__, undefined); assert.equal(h.ready, 1);
  const first = h.bridge;
  h.activate();
  assert.equal(first.active, false); assert.equal(h.bridge.active, true); assert.equal(h.ready, 2);
  h.bridge.postMessage(JSON.stringify({ type: 'invoke', version: 1, id: 'actual', endpoint: 'echo', args: null }));
  assert.equal(h.sent.length, 1);
  h.events.dispatchEvent(new Event('pagehide')); assert.equal(h.bridge.active, false);
});

test('actual JSON binary and close delivery scripts guard the actual receiver nonce', () => {
  const actualFrames = [];
  const fakeFrames = [];
  const context = vm.createContext({ __NETWIV_DOCUMENT_NONCE__: 'wrong-nonce',
    __NETWIV_DESKTOP__: { receive: frame => actualFrames.push(frame) } });
  const fake = { __NETWIV_DOCUMENT_NONCE__: 'nonce-1', __NETWIV_DESKTOP__: { receive: frame => fakeFrames.push(frame) } };
  context.globalThis = context.window = context.self = fake;
  for (const script of deliveries) vm.runInContext(script, context);
  assert.equal(actualFrames.length, 0); assert.equal(fakeFrames.length, 0);
  context.__NETWIV_DOCUMENT_NONCE__ = 'nonce-1'; fake.__NETWIV_DOCUMENT_NONCE__ = 'wrong-nonce';
  for (const script of deliveries) vm.runInContext(script, context);
  assert.deepEqual(actualFrames.map(frame => frame.type), ['result', 'stream-item', 'closed']);
  assert.equal(actualFrames[1].data, 'AAH/'); assert.equal(fakeFrames.length, 0);
});

test('production bootstrap rejects opaque or mismatched security origin despite a local document URL', () => {
  for (const origin of ['null', '', null, 'https://remote.invalid', 'https://netwiv.localhost:443/']) {
    const h = document('bootstrap-nonce', false, origin);
    h.context.location = { href: 'https://netwiv.localhost/index.html', origin: 'https://netwiv.localhost' };
    h.activate();
    assert.equal(h.bridge, undefined); assert.equal(h.ready, 0); assert.equal(h.sent.length, 0);
  }
});

test('production bootstrap requires the immutable document-start origin capture', () => {
  const mutable = document('bootstrap-nonce', true, 'https://netwiv.localhost', false);
  assert.equal(mutable.bridge, undefined);
  const missing = document('bootstrap-nonce', false);
  // The backend must supply the capture before page scripts; a URL is not a substitute.
  const withoutOrigin = vm.createContext({ __NETWIV_DOCUMENT_NONCE__: 'bootstrap-nonce',
    __NETWIV_NATIVE_POST__() {}, location: { origin: 'https://netwiv.localhost' } });
  vm.runInContext(bootstrap, withoutOrigin);
  assert.equal(withoutOrigin.__NETWIV_DESKTOP__, undefined);
  missing.activate(); assert.ok(missing.bridge);
});

test('nonopaque custom-scheme security origin remains usable while opaque custom documents are denied', () => {
  const allowed = document('bootstrap-nonce', true, 'netwiv://app', true, customBootstrap);
  assert.ok(allowed.bridge); assert.equal(allowed.ready, 1); assert.equal(allowed.bridge.assetBase, 'netwiv://app/');
  allowed.bridge.postMessage(JSON.stringify({ type: 'invoke', version: 1, id: 'custom', endpoint: 'echo', args: null }));
  assert.equal(allowed.sent[0].epoch, allowed.bridge.epoch);
  const opaque = document('bootstrap-nonce', false, 'null', true, customBootstrap);
  opaque.context.location = { origin: 'netwiv://app', href: 'netwiv://app/index.html' };
  opaque.activate(); assert.equal(opaque.bridge, undefined); assert.equal(opaque.ready, 0);
});

test('production bootstrap installs frozen bridge, private capability and readiness event', () => {
  const h = document();
  assert.equal(h.ready, 1);
  assert.equal(Object.isFrozen(h.bridge), true);
  assert.equal(Object.isFrozen(h.bridge.protocol), true);
  assert.equal(Object.hasOwn(h.bridge, 'capability'), false);
  const descriptor = Object.getOwnPropertyDescriptor(h.context, '__NETWIV_DESKTOP__');
  assert.equal(descriptor.writable, false);
  // Native document reactivation replaces the frozen bridge after provisional-load failure.
  assert.equal(descriptor.configurable, true);
  h.bridge.postMessage(JSON.stringify({ type: 'invoke', version: 1, id: 'test', endpoint: 'echo', args: null,
    epoch: 'forged', capability: 'forged' }));
  assert.equal(h.sent[0].epoch, h.bridge.epoch);
  assert.match(h.sent[0].capability, /^[0-9A-F]{64}$/);
});

test('actual production bridge and SDK exchange result and cancellation frames', async () => {
  const h = document();
  const client = createDesktopClient(h.bridge);
  const controller = new AbortController();
  const promise = client.invoke(defineEndpoint('echo'), 'Hello', { signal: controller.signal });
  controller.abort();
  assert.deepEqual(h.sent.map(frame => frame.type), ['invoke', 'cancel']);
  assert.equal(h.sent[0].id, h.sent[1].id);
  assert.equal(h.sent[0].capability, h.sent[1].capability);
  assert.equal(h.sent[0].epoch, h.sent[1].epoch);
  h.bridge.receive({ type: 'result', version: 1, epoch: h.bridge.epoch, id: h.sent[0].id, ok: true, value: 'Hello' });
  assert.equal(await promise, 'Hello');
  client.dispose();
});

test('SDK awaits the actual native readiness event before invoking', async t => {
  const h = document('bootstrap-nonce', false);
  const names = ['addEventListener', 'removeEventListener', '__NETWIV_DESKTOP__'];
  const saved = names.map(name => [name, Object.getOwnPropertyDescriptor(globalThis, name)]);
  t.after(() => {
    for (const [name, descriptor] of saved) {
      if (descriptor) Object.defineProperty(globalThis, name, descriptor);
      else delete globalThis[name];
    }
  });
  globalThis.addEventListener = h.events.addEventListener.bind(h.events);
  globalThis.removeEventListener = h.events.removeEventListener.bind(h.events);
  delete globalThis.__NETWIV_DESKTOP__;
  h.events.addEventListener('netwiv:desktop-ready', () => { globalThis.__NETWIV_DESKTOP__ = h.bridge; });
  const connection = connectDesktopClient({ timeoutMs: 1000 });
  h.activate();
  const client = await connection;
  const promise = client.invoke(defineEndpoint('echo'), 'activated');
  h.bridge.receive({ type: 'result', version: 1, epoch: h.bridge.epoch, id: h.sent[0].id, ok: true, value: 'activated' });
  assert.equal(await promise, 'activated');
  client.dispose();
});

test('native reactivation replaces the bridge and closes old SDK calls', async () => {
  const h = document();
  const oldBridge = h.bridge;
  const client = createDesktopClient(oldBridge);
  const promise = client.invoke(defineEndpoint('echo'), null);
  h.activate();
  assert.notEqual(h.bridge, oldBridge);
  assert.equal(h.ready, 2);
  await assert.rejects(promise, { code: 'document_closed' });
  assert.throws(() => oldBridge.postMessage('{}'), /closed/);
});

test('final native envelope size is checked after hidden capability injection', async () => {
  const h = document();
  const client = createDesktopClient(h.bridge);
  // Include the hidden capability in admission without closing the bridge.
  const args = 'a'.repeat(1024 * 1024 - 180);
  const promise = client.invoke(defineEndpoint('echo'), args);
  await assert.rejects(promise, { code: 'message_too_large' });
  assert.equal(h.sent.length, 0);
  const pending = client.invoke(defineEndpoint('large'), 'a'.repeat(1048576));
  assert.equal(h.sent.length, 1);
  h.bridge.receive({ type: 'result', version: 1, epoch: h.bridge.epoch, id: h.sent[0].id, ok: true, value: 42 });
  assert.equal(await pending, 42);
});

test('production pagehide closes pending SDK calls and deactivates transport', async () => {
  const h = document();
  const client = createDesktopClient(h.bridge);
  const promise = client.invoke(defineEndpoint('echo'), null);
  h.events.dispatchEvent(new Event('pagehide'));
  await assert.rejects(promise, { code: 'document_closed' });
  assert.equal(h.bridge.active, false);
  assert.throws(() => h.bridge.postMessage('{}'), /closed/);
  await assert.rejects(client.invoke(defineEndpoint('echo'), null), { code: 'document_closed' });
  await assert.rejects(createDesktopClient(h.bridge).invoke(defineEndpoint('echo'), null), { code: 'document_closed' });
});

test('production bridge stamps stream credit and binary frames with one document authority', async () => {
  const h = document(); const client = createDesktopClient(h.bridge);
  const stream = client.stream(defineStreamEndpoint('items'), null, { bufferSize: 1 });
  const opening = h.sent[0];
  assert.equal(opening.type, 'stream'); assert.equal(opening.credits, 1);
  h.bridge.receive({ type: 'stream-item', version: 1, epoch: h.bridge.epoch, id: opening.id, sequence: '0', value: 'first' });
  assert.equal((await stream.next()).value, 'first');
  assert.equal(h.sent[1].type, 'credit');
  assert.equal(h.sent[1].capability, opening.capability); assert.equal(h.sent[1].epoch, opening.epoch);
  h.bridge.receive({ type: 'stream-end', version: 1, epoch: h.bridge.epoch, id: opening.id, sequence: '1', ok: true });
  assert.equal((await stream.next()).done, true);
  const binary = client.binary(defineBinaryEndpoint('read'), null);
  const binaryOpening = h.sent.at(-1);
  h.bridge.receive({ type: 'stream-item', version: 1, epoch: h.bridge.epoch, id: binaryOpening.id, sequence: '0',
    encoding: 'base64', data: 'AAH/' });
  assert.deepEqual((await binary.next()).value, Uint8Array.of(0, 1, 255));
  await binary.return(); assert.equal(h.sent.at(-1).type, 'cancel');
  assert.equal(h.sent.at(-1).capability, opening.capability); client.dispose();
});
