import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import path from 'node:path';
import test from 'node:test';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

// Execute the actual compiled Core bootstrap. Optional isolated build:
// dotnet build tests/NetWiv.Desktop.Tests -c Release --artifacts-path artifacts/core-raw-managed-m1
// node tests/desktop-api/raw-bootstrap.test.mjs --artifacts-path artifacts/core-raw-managed-m1
const root = fileURLToPath(new URL('../..', import.meta.url));
const args = process.argv.slice(2);
assert.ok(args.length === 0 || args.length === 2 && args[0] === '--artifacts-path');
const assembly = args.length ? path.join(path.resolve(root, args[1]), 'bin/NetWiv.Desktop.Tests/release/NetWiv.Desktop.Tests.dll')
  : path.join(root, 'tests/NetWiv.Desktop.Tests/bin/Release/net8.0/NetWiv.Desktop.Tests.dll');
function script(binary) {
  const result = spawnSync('dotnet', [assembly, binary ? '--print-bootstrap-binary' : '--print-bootstrap'],
    { cwd: root, encoding: 'utf8', windowsHide: true });
  assert.equal(result.status, 0, `Build the current Core fixture first:\n${result.stdout}\n${result.stderr}`);
  assert.ok(result.stdout.trim().startsWith('(()=>{'));
  return result.stdout.trim();
}
const binary = script(true);
const normal = script(false);

function document(descriptor, old) {
  const events = [];
  const context = vm.createContext({ TextEncoder, Event,
    __NETWIV_DOCUMENT_NONCE__: 'bootstrap-nonce',
    __NETWIV_NATIVE_POST__: () => {},
    addEventListener() {},
    dispatchEvent(event) { events.push(event.type); },
  });
  Object.defineProperty(context, '__NETWIV_DOCUMENT_ORIGIN__', { value: 'https://netwiv.localhost' });
  if (descriptor) Object.defineProperty(context, '__NETWIV_BIND_BINARY_RECEIVER__', descriptor);
  if (old) context.__NETWIV_DESKTOP__ = old;
  return { context, events, run(source = binary) { vm.runInContext(source, context); } };
}

test('non-opt-in bootstrap never reads or invokes a guest-defined binary binder', () => {
  let reads = 0;
  const h = document({ get() { reads++; throw new Error('guest accessor must not run'); } });
  h.run(normal);
  assert.equal(reads, 0);
  assert.equal(h.context.__NETWIV_DESKTOP__.active, true);
  assert.deepEqual(h.events, ['netwiv:desktop-ready']);
});

test('binary bootstrap rejects missing mutable and accessor binders without invoking guest accessors', () => {
  let calls = 0;
  for (const descriptor of [undefined, { value() { calls++; }, writable: true },
    { value() { calls++; }, configurable: true }, { get() { calls++; return () => {}; } }, { value: 42 }]) {
    const h = document(descriptor);
    assert.throws(() => h.run(), /native binary receiver is unavailable/);
    assert.deepEqual(h.events, []);
    assert.equal(h.context.__NETWIV_DESKTOP__, undefined);
  }
  assert.equal(calls, 0);
});

test('binary binder receives the lexical receiver and epoch before old bridge callbacks or public readiness', () => {
  const order = [];
  let receiver, epoch, argumentCount;
  const old = { epoch: 'old', receive(message) {
    order.push('old-closed'); assert.equal(message.type, 'closed');
    assert.equal(typeof receiver, 'function');
    // Reentrant old application code can replace the public bridge. The binding must already
    // point to the new lexical closure, independently of the configurable global property.
    h.context.__NETWIV_DESKTOP__ = { receive() { throw new Error('wrong global bridge'); } };
  } };
  const h = document({ value(...values) {
    order.push('bind'); [receiver, epoch] = values; argumentCount = values.length;
    assert.equal(h.context.__NETWIV_DESKTOP__, old);
  } }, old);
  h.context.dispatchEvent = event => { order.push(event.type); };
  h.run();
  const bridge = h.context.__NETWIV_DESKTOP__;
  assert.equal(argumentCount, 2); // No hidden capability is exposed to the optional hook.
  assert.equal(receiver, bridge.receive);
  assert.equal(epoch, bridge.epoch);
  assert.deepEqual(order, ['bind', 'old-closed', 'netwiv:desktop-ready']);
  const received = [];
  bridge.subscribe(message => received.push(message));
  Object.defineProperty(h.context, '__NETWIV_DESKTOP__', { value: { receive() { throw new Error('wrong global bridge'); } } });
  receiver({ type: 'stream-item', epoch, sequence: '9007199254740993', id: 'id\0한', encoding: 'base64', data: 'AA==' });
  assert.equal(received.length, 1);
  assert.equal(received[0].sequence, '9007199254740993');
  assert.equal(received[0].id, 'id\0한');
});

test('stale or opaque actual documents cannot bind despite forged global aliases', () => {
  for (const [nonce, origin] of [['old', 'https://netwiv.localhost'], ['bootstrap-nonce', 'null']]) {
    let calls = 0;
    const h = document({ value() { calls++; } });
    // Use a fresh actual receiver to vary immutable identity independently of forged aliases.
    const actual = vm.createContext({ TextEncoder, Event, __NETWIV_DOCUMENT_NONCE__: nonce,
      __NETWIV_NATIVE_POST__: () => {}, __NETWIV_BIND_BINARY_RECEIVER__: h.context.__NETWIV_BIND_BINARY_RECEIVER__ });
    Object.defineProperty(actual, '__NETWIV_DOCUMENT_ORIGIN__', { value: origin });
    actual.globalThis = actual.window = actual.self = h.context;
    vm.runInContext(binary, actual);
    assert.equal(calls, 0);
    assert.equal(actual.__NETWIV_DESKTOP__, undefined);
  }
});
