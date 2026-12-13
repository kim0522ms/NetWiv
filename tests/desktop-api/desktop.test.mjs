import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { createDesktopClient, createDesktopApi, desktopEndpoints, WindowCapability, WindowInteractionCapability, WebViewCapability, DesktopCapability, BrowsingDataKind,
  toPhysical, toLogical, DesktopError } from '../../packages/desktop-api/lib/index.js';

function host(answer = () => true) {
  const listeners = new Set();
  const sent = [];
  const emit = value => { for (const listener of listeners) listener({ version: 1, epoch: 'document', ...value }); };
  const bridge = {
    protocol: { major: 1, minor: 0 }, epoch: 'document', assetBase: 'https://netwiv.localhost/',
    subscribe(listener) { listeners.add(listener); return () => listeners.delete(listener); },
    postMessage(json) {
      const request = JSON.parse(json); sent.push(request);
      if (request.type === 'invoke') queueMicrotask(() => {
        try { emit({ type: 'result', id: request.id, ok: true, value: answer(request) }); }
        catch { emit({ type: 'result', id: request.id, ok: false, error: { code: 'permission_denied', message: 'Denied' } }); }
      });
    },
  };
  const client = createDesktopClient(bridge);
  return { client, api: createDesktopApi(client), sent, emit };
}

test('native file handles belong to the selecting client and cannot be forged by name', async () => {
  const paths = ['/tmp/a/one.txt', '/tmp/b/one.txt'];
  const current = host(() => ({ outcome: 'Accepted', paths }));
  const files = await current.api.dialog.selectFiles({ kind: 'OpenFiles' });
  assert.equal(current.sent[0].endpoint, 'desktop.dialog.file');
  assert.deepEqual(files.map(file => file.name), ['one.txt', 'one.txt']);
  assert.equal(await current.api.getFilePath(files[0]), paths[0]);
  assert.equal(await createDesktopApi(current.client).getFilePath(files[1]), paths[1]);
  await assert.rejects(host().api.getFilePath(files[0]), { code: 'file_path_unavailable' });
  await assert.rejects(current.api.getFilePath({ ...files[0] }), { code: 'file_path_unavailable' });
  await assert.rejects(current.api.dialog.selectFiles({ kind: 'SaveFile' }), { code: 'invalid_args' });
  assert.deepEqual(await host(() => ({ outcome: 'CancelledByUser', paths })).api.dialog.selectFiles({ kind: 'OpenFile' }), []);
});

test('browser file paths use a separate attachment and rejected files do not close IPC', async () => {
  const file = new File(['data'], 'fixture.txt');
  await assert.rejects(host().api.getFilePath(file), { code: 'unsupported' });
  let receive;
  const client = createDesktopClient({
    protocol: { major: 1, minor: 0 }, epoch: 'document', assetBase: '', supportsFileObjects: true,
    subscribe(fn) { receive = fn; return () => {}; },
    postMessage(envelope, attachment) {
      if (attachment !== file) throw new Error('not backed');
      const request = JSON.parse(envelope);
      assert.equal(request.endpoint, 'desktop.webview.getFilePath');
      assert.deepEqual(request.args, {});
      receive({ version: 1, epoch: 'document', type: 'result', id: request.id, ok: true, value: 'fixture' });
    }
  });
  await assert.rejects(client.getFilePath({}), { code: 'invalid_args' });
  await assert.rejects(client.getFilePath(new File([], 'unbacked')), { code: 'file_path_unavailable' });
  assert.equal(await createDesktopApi(client).getFilePath(file), 'fixture');
  client.dispose();
});

test('typed desktop wrapper matches every statically registered backend endpoint', () => {
  const directory = new URL('../../src/NetWiv.Desktop.Bindings/', import.meta.url);
  const source = readdirSync(directory).filter(name => name.startsWith('DesktopGuestBindings') && name.endsWith('.cs'))
    .map(name => readFileSync(new URL(name, directory), 'utf8')).join('\n');
  const ids = [...source.matchAll(/(?:Add|AddAsync|Mutate)\(endpoints,\s*"([^"]+)"/g)].map(match => `desktop.${match[1]}`);
  ids.push(...[...source.matchAll(/Prefix \+ "([^"]+)"/g)].map(match => `desktop.${match[1]}`));
  assert.deepEqual(Object.values(desktopEndpoints).map(endpoint => endpoint.id).sort(), [...new Set(ids)].sort());
  assert.ok(Object.isFrozen(desktopEndpoints));
});

test('window and WebView methods preserve authenticated default target and explicit target arguments', async () => {
  const current = host(request => request.endpoint === 'desktop.app.info'
    ? { name: 'App', version: '1', windowId: 'main' } : true);
  assert.equal((await current.api.app.info()).windowId, 'main');
  await current.api.window().setTitle('Own');
  await current.api.window('settings').setTitle('Settings');
  await current.api.window().setClientSize({ width: 640, height: 480 });
  await current.api.webview().setZoom(1.5);
  await current.api.webview('settings').navigate('https://example.invalid/');
  const invokes = current.sent.filter(request => request.type === 'invoke');
  assert.deepEqual(invokes.map(request => [request.endpoint, request.args]), [
    ['desktop.app.info', {}], ['desktop.window.title', { title: 'Own' }],
    ['desktop.window.title', { windowId: 'settings', title: 'Settings' }],
    ['desktop.window.clientSize', { size: { width: 640, height: 480 } }],
    ['desktop.webview.zoom', { factor: 1.5 }],
    ['desktop.webview.navigate', { windowId: 'settings', url: 'https://example.invalid/' }],
  ]);
  assert.ok(invokes.every(request => !Object.hasOwn(request, 'windowId') && !Object.hasOwn(request, 'capability')));
  current.client.dispose();
});

test('RGBA images use base64 and bounded binary chunks, then close once', async () => {
  const current = host(request => request.endpoint === 'desktop.image.create'
    ? { token: 'opaque-image', width: request.args.width, height: request.args.height } : true);
  const image = await current.api.createImage(1, 1, new Uint8Array([1, 2, 3, 255]));
  assert.equal(image.width, 1); assert.equal(image.height, 1);
  assert.equal(current.sent[0].args.rgba, 'AQID/w==');
  const pixels = image.pixels({ bufferSize: 1 });
  const request = current.sent.at(-1);
  assert.equal(request.endpoint, 'desktop.image.pixels'); assert.equal(request.credits, 1);
  const next = pixels.next();
  current.emit({ type: 'stream-ready', id: request.id, kind: 'binary' });
  current.emit({ type: 'stream-item', id: request.id, sequence: '0', encoding: 'base64', data: 'AQID/w==' });
  assert.deepEqual((await next).value, new Uint8Array([1, 2, 3, 255]));
  current.emit({ type: 'stream-end', id: request.id, sequence: '1', ok: true });
  assert.equal((await pixels.next()).done, true);
  await image.close(); await image.close();
  assert.equal(current.sent.filter(request => request.endpoint === 'desktop.resource.close').length, 1);
  assert.throws(() => image.pixels(), error => error instanceof DesktopError && error.code === 'disposed');
  const count = current.sent.length;
  await assert.rejects(current.api.createImage(2, 1, new Uint8Array(4)), { code: 'invalid_args' });
  assert.equal(current.sent.length, count);
  current.client.dispose();
});

test('menu and tray resources retain declared state and opaque identities', async () => {
  const current = host(request => request.endpoint.endsWith('.create') ? { token: request.endpoint } : true);
  const menu = await current.api.createMenu([{ id: 'file', text: 'File', enabled: false,
    children: [{ id: 'open', text: 'Open', shortcut: { key: 'O', modifiers: 'Primary' } }] }]);
  assert.equal(current.sent[0].args.items[0].enabled, false);
  await menu.attach(); await menu.update('open', { text: 'Open file', enabled: false }); await menu.detach();
  assert.deepEqual(current.sent[1].args, { token: 'desktop.menu.create' });
  const tray = await current.api.createTray('App');
  await tray.setVisible(false); await tray.update('Ready');
  assert.deepEqual(current.sent.at(-2).args, { token: 'desktop.tray.create', visible: false });
  await menu.close(); await tray.close();
  current.client.dispose();
});

test('endpoint denial and cancellation remain observable through the convenience API', async () => {
  const denied = host(() => { throw new Error('deny'); });
  await assert.rejects(denied.api.window('other').setTitle('Denied'), { code: 'permission_denied' });
  const controller = new AbortController(); controller.abort();
  const count = denied.sent.length;
  await assert.rejects(denied.api.app.info({ signal: controller.signal }), { code: 'cancelled' });
  assert.equal(denied.sent.length, count);
  denied.client.dispose();
});

test('resource close cancels owned streams without needing more consumer credit', async () => {
  const current = host(request => request.endpoint === 'desktop.tray.create' ? { token: 'tray-token' } : true);
  const tray = await current.api.createTray('App');
  const stream = tray.events({ bufferSize: 1 });
  const subscription = current.sent.at(-1);
  current.emit({ type: 'stream-item', id: subscription.id, sequence: '0', value: { activation: 'LeftClick' } });
  await Promise.all([tray.close(), tray.close()]);
  assert.equal(current.sent.filter(request => request.endpoint === 'desktop.resource.close').length, 1);
  assert.ok(current.sent.some(request => request.type === 'cancel' && request.id === subscription.id));
  assert.equal((await stream.next()).done, true);
  current.client.dispose();
});

test('application environment, browsing-data and tray geometry remain explicit typed calls', async () => {
  const current = host(request => {
    if (request.endpoint === 'desktop.app.capabilities') return { capabilities: 3, canRestart: false };
    if (request.endpoint === 'desktop.app.monitors') return [{ id: 'primary', scaleFactor: 1.5 }];
    if (request.endpoint === 'desktop.webview.browsingData') return 3;
    if (request.endpoint === 'desktop.tray.create') return { token: 'tray' };
    if (request.endpoint === 'desktop.tray.rectangle') return null;
    return true;
  });
  assert.equal((await current.api.app.capabilities()).capabilities & DesktopCapability.Monitors, 1);
  assert.equal((await current.api.app.monitors())[0].scaleFactor, 1.5);
  await current.api.app.hide(); await current.api.app.show(); await current.api.app.restart();
  assert.deepEqual(current.sent.at(-1).args, {});
  assert.equal(await current.api.webview().browsingData(), 3);
  await current.api.webview().clearBrowsingData(BrowsingDataKind.Cache);
  assert.deepEqual(current.sent.at(-1).args, { kinds: 2 });
  const tray = await current.api.createTray('App');
  assert.equal(await tray.rectangle(), null);
  await current.api.createMenu([{ id: 'icon', text: 'Icon', imageToken: 'owned-image' }]);
  assert.equal(current.sent.at(-1).args.items[0].imageToken, 'owned-image');
  current.client.dispose();
});

test('capability bits and DPI rounding preserve the owned desktop contract', () => {
  assert.equal(WindowCapability.Focus, 2048); assert.equal(WebViewCapability.CloseDevTools, 128);
  assert.equal(toPhysical(1, 1.5), 2); assert.equal(toPhysical(-1, 1.5), -2);
  assert.equal(toLogical(300, 1.5), 200);
  assert.throws(() => toPhysical(Number.MAX_VALUE, 2), { code: 'invalid_args' });
  assert.throws(() => toPhysical(1, 0), { code: 'invalid_args' });
  assert.throws(() => toLogical(1, Number.NaN), { code: 'invalid_args' });
});

test('advanced interactions and appearance use typed IDs and carry window scopes without native handles', async () => {
  const current = host(request => request.endpoint === 'desktop.window.interactionCapabilities' ? 4097
    : request.endpoint === 'desktop.webview.presentationCapabilities' ? { appearance: 3, printing: 1 } : true);
  assert.equal(await current.api.window().interactionCapabilities(), 4097);
  await current.api.window().setCursor('Pointer');
  await current.api.window().beginResizeDrag('BottomRight');
  await current.api.window().setTaskbarProgress({ state: 'Normal', value: 0.5 });
  await current.api.window('dialog').setOwner('main');
  assert.deepEqual(current.sent.at(-1).args, { windowId: 'dialog', ownerWindowId: 'main' });
  await current.api.webview().setUserAgent(null);
  await current.api.webview().setBackgroundColor({ red: 1, green: 2, blue: 3 });
  assert.deepEqual(current.sent.at(-1).args, { color: { red: 1, green: 2, blue: 3 } });
  assert.deepEqual(await current.api.webview().presentationCapabilities(), { appearance: 3, printing: 1 });
  await current.api.webview().print();
  assert.deepEqual(current.sent.at(-1).args, { dialog: 'System' });
  assert.ok(current.sent.every(request => !Object.hasOwn(request.args, 'handle')));
  current.client.dispose();
});

test('cursor confinement is a separately authorized stream with explicit cancellation', async () => {
  const current = host(() => 8192);
  assert.equal(await current.api.window().interactionCapabilities(), WindowInteractionCapability.CursorConfinementRequest);
  const control = new AbortController();
  const stream = current.api.window('viewer').requestCursorConfinement({ signal: control.signal });
  const request = current.sent.at(-1);
  assert.equal(request.endpoint, 'desktop.window.cursorConfinement');
  assert.equal(request.type, 'stream');
  assert.deepEqual(request.args, { windowId: 'viewer' });
  for (const [sequence, value] of ['Pending', 'Active'].entries()) {
    current.emit({ type: 'stream-item', id: request.id, sequence: String(sequence), value });
    assert.equal((await stream.next()).value, value);
  }
  control.abort();
  assert.ok(current.sent.some(frame => frame.type === 'cancel' && frame.id === request.id));
  current.client.dispose();
});

test('clipboard clearing is a separate strict empty endpoint and reports its capability', async () => {
  const current = host(request => request.endpoint === 'desktop.services.capabilities' ? { clipboardClear: true } : true);
  assert.equal((await current.api.capabilities()).clipboardClear, true);
  await current.api.clipboard.clear();
  assert.equal(current.sent.at(-1).endpoint, 'desktop.clipboard.clear');
  assert.deepEqual(current.sent.at(-1).args, {});
  current.client.dispose();
});

test('known directories use declared enum names and omit guest application identity', async () => {
  const current = host(() => ({ path: 'synthetic/Downloads' }));
  assert.equal(await current.api.knownDirectory('Downloads'), 'synthetic/Downloads');
  assert.equal(current.sent.at(-1).endpoint, 'desktop.path.knownDirectory');
  assert.deepEqual(current.sent.at(-1).args, { directory: 'Downloads' });
  current.client.dispose();
});

test('current and point monitor queries keep target scopes and nullable results', async () => {
  const current = host(request => request.endpoint === 'desktop.app.currentMonitor' ? { id: 'primary', scaleFactor: 1.5 } : null);
  assert.equal((await current.api.app.currentMonitor()).id, 'primary');
  assert.deepEqual(current.sent.at(-1).args, {});
  await current.api.app.currentMonitor('settings');
  assert.deepEqual(current.sent.at(-1).args, { windowId: 'settings' });
  assert.equal(await current.api.app.monitorFromPoint({ x: -1, y: 30 }), null);
  assert.deepEqual(current.sent.at(-1).args, { point: { x: -1, y: 30 } });
  assert.equal(DesktopCapability.CurrentMonitor, 4);
  assert.equal(DesktopCapability.MonitorFromPoint, 8);
  current.client.dispose();
});

test('custom message labels, OpenFolders and extended known directories retain their owned DTO shapes', async () => {
  const current = host(request => request.endpoint === 'desktop.dialog.message' ? 'Yes'
    : request.endpoint === 'desktop.dialog.file' ? { outcome: 'Accepted', paths: ['synthetic/one', 'synthetic/two'] }
      : { path: 'synthetic/AppLog' });
  const options = { title: 'Confirm', message: 'Choose', buttons: 'YesNoCancel', yesLabel: 'Proceed', noLabel: 'Skip', cancelLabel: 'Back' };
  assert.equal(await current.api.dialog.message(options), 'Yes');
  assert.deepEqual(current.sent.at(-1).args, { options });
  const result = await current.api.dialog.file({ kind: 'OpenFolders' }, 'settings');
  assert.deepEqual(result.paths, ['synthetic/one', 'synthetic/two']);
  assert.deepEqual(current.sent.at(-1).args, { windowId: 'settings', options: { kind: 'OpenFolders' } });
  assert.equal(await current.api.knownDirectory('AppLog'), 'synthetic/AppLog');
  assert.deepEqual(current.sent.at(-1).args, { directory: 'AppLog' });
  current.client.dispose();
});

test('event readiness acknowledges native registration before emit and unwraps scoped events', async () => {
  const current = host(() => ({ delivered: 2 }));
  const subscription = current.api.events.listen('route', { scope: 'Window', bufferSize: 1 });
  const request = current.sent.at(-1);
  assert.deepEqual(request.args, { name: 'route', scope: 'Window', once: false });
  let ready = false; void subscription.ready.then(() => { ready = true; });
  assert.equal(ready, false);
  current.emit({ type: 'stream-item', id: request.id, sequence: '0', value: { kind: 'Ready', event: null } });
  await subscription.ready;
  assert.ok(current.sent.some(frame => frame.type === 'credit' && frame.id === request.id && frame.sequence === '0'));
  assert.deepEqual(await current.api.events.emit('route', { value: 1 }), { delivered: 2 });
  assert.deepEqual(current.sent.at(-1).args, { name: 'route', payload: { value: 1 }, target: { kind: 'Window' } });
  const next = subscription.next();
  const event = { name: 'route', payload: { value: 1 }, target: { kind: 'Window', windowId: 'main' } };
  current.emit({ type: 'stream-item', id: request.id, sequence: '1', value: { kind: 'Event', event } });
  assert.deepEqual((await next).value, event);
  await subscription.unsubscribe();
  assert.equal((await subscription.next()).done, true);
  assert.ok(current.sent.some(frame => frame.type === 'cancel' && frame.id === request.id));
  current.client.dispose();
});

test('once requests server retirement and cancels its iterator after exactly one scoped event', async () => {
  const current = host();
  const result = current.api.events.once('once', { scope: 'WebView', bufferSize: 1 });
  const request = current.sent.at(-1);
  assert.deepEqual(request.args, { name: 'once', scope: 'WebView', once: true });
  current.emit({ type: 'stream-item', id: request.id, sequence: '0', value: { kind: 'Ready', event: null } });
  const event = { name: 'once', payload: 1, target: { kind: 'WebView', webViewId: 'child' } };
  current.emit({ type: 'stream-item', id: request.id, sequence: '1', value: { kind: 'Event', event } });
  assert.deepEqual(await result, event);
  assert.equal(current.sent.filter(frame => frame.type === 'cancel' && frame.id === request.id).length, 1);
  current.emit({ type: 'stream-item', id: request.id, sequence: '2', value: { kind: 'Event', event: { ...event, payload: 2 } } });
  current.client.dispose();
});

test('event readiness rejects denied, cancelled and navigated registrations without orphaned readers', async () => {
  const denied = host();
  const rejected = denied.api.events.listen('denied'); const request = denied.sent.at(-1);
  denied.emit({ type: 'stream-end', id: request.id, sequence: '0', ok: false, error: { code: 'permission_denied', message: 'Denied' } });
  await assert.rejects(rejected.ready, { code: 'permission_denied' });
  await assert.rejects(rejected.next(), { code: 'permission_denied' });
  denied.client.dispose();
  const cancelled = host(); const subscription = cancelled.api.events.listen('cancelled');
  await subscription.unsubscribe();
  await assert.rejects(subscription.ready, { code: 'cancelled' });
  assert.equal((await subscription.next()).done, true);
  cancelled.client.dispose();
  const navigated = host(); const old = navigated.api.events.listen('old');
  navigated.emit({ type: 'closed' });
  await assert.rejects(old.ready, { code: 'document_closed' });
  navigated.client.dispose();
});

test('event consumers reject mismatched frame scopes and invalid readiness without extra bus authority', async () => {
  const current = host(() => ({ delivered: 0 }));
  const subscription = current.api.events.listen('scope'); const request = current.sent.at(-1);
  current.emit({ type: 'stream-item', id: request.id, sequence: '0', value: { kind: 'Ready', event: null } });
  await subscription.ready;
  const next = subscription.next();
  current.emit({ type: 'stream-item', id: request.id, sequence: '1', value: { kind: 'Event', event: { name: 'scope', payload: 1, target: { kind: 'App' } } } });
  await assert.rejects(next, { code: 'protocol_error' });
  const wrong = current.api.events.listen('wrong'); const wrongRequest = current.sent.at(-1);
  current.emit({ type: 'stream-item', id: wrongRequest.id, sequence: '0', value: { kind: 'Event', event: { name: 'wrong', payload: 1, target: { kind: 'Window', windowId: 'main' } } } });
  await assert.rejects(wrong.ready, { code: 'protocol_error' });
  await current.api.events.emit('app', 1, { kind: 'App' });
  assert.deepEqual(current.sent.at(-1).args.target, { kind: 'App' });
  await current.api.events.emit('view', 1, { kind: 'WebView', webViewId: 'child' });
  assert.deepEqual(current.sent.at(-1).args.target, { kind: 'WebView', webViewId: 'child' });
  current.client.dispose();
});

test('creation and exact child control preserve explicit IDs without browser profiles or implicit grants', async () => {
  const current = host(request => request.endpoint === 'desktop.window.create'
    ? { windowId: request.args.windowId, webViewId: `${request.args.windowId}:main` }
    : request.endpoint === 'desktop.webview.create'
      ? { windowId: request.args.windowId ?? 'main', webViewId: request.args.webViewId, isPrimary: false } : true);
  assert.deepEqual(await current.api.createWindow({ windowId: 'settings', title: 'Settings', width: 300, height: 200 }),
    { windowId: 'settings', webViewId: 'settings:main' });
  const bounds = { x: 1, y: 2, width: 30, height: 40 };
  assert.equal((await current.api.createWebView({ webViewId: 'pane', bounds })).windowId, 'main');
  await current.api.webviews('settings');
  assert.deepEqual(current.sent.at(-1).args, { windowId: 'settings' });
  const child = current.api.webview({ webViewId: 'pane' });
  await child.navigate('https://example.invalid/');
  assert.deepEqual(current.sent.at(-1).args, { webViewId: 'pane', url: 'https://example.invalid/' });
  await child.setBounds(bounds); await child.setVisible(false);
  assert.deepEqual(current.sent.at(-1).args, { webViewId: 'pane', value: false });
  await child.reparent('settings', bounds);
  assert.deepEqual(current.sent.at(-1).args, { webViewId: 'pane', destinationWindowId: 'settings', bounds });
  await child.close();
  assert.deepEqual(current.sent.at(-1).args, { webViewId: 'pane' });
  assert.ok(current.sent.every(request => !Object.hasOwn(request.args, 'profileDirectory')));
  current.client.dispose();
});

test('clipboard and notification wrappers preserve nullable values, owned image tokens and host identity', async () => {
  const current = host(request => request.endpoint === 'desktop.clipboard.readText' ? null
    : request.endpoint === 'desktop.clipboard.readHtml' ? '<b>synthetic</b>'
      : request.endpoint === 'desktop.clipboard.readImage' ? { token: 'clipboard-image', width: 1, height: 1 }
        : request.endpoint === 'desktop.notifications.send' ? { id: 'submitted' } : true);
  assert.equal(await current.api.clipboard.readText(), null);
  assert.equal(await current.api.clipboard.readHtml(), '<b>synthetic</b>');
  await current.api.clipboard.writeText('Text'); await current.api.clipboard.writeHtml('<b>HTML</b>');
  assert.deepEqual(current.sent.at(-1).args, { text: '<b>HTML</b>' });
  const image = await current.api.clipboard.readImage();
  assert.equal(image.width, 1);
  await current.api.clipboard.writeImage(image);
  assert.deepEqual(current.sent.at(-1).args, { token: 'clipboard-image' });
  assert.deepEqual(await current.api.notify({ title: 'Title', body: 'Body' }), { id: 'submitted' });
  assert.deepEqual(current.sent.at(-1).args, { title: 'Title', body: 'Body' });
  await image.close(); current.client.dispose();
});

test('semantic global shortcuts use owned resources and closing cancels their event streams', async () => {
  const current = host(request => request.endpoint === 'desktop.shortcuts.register' ? { token: 'shortcut' } : true);
  const shortcut = await current.api.registerShortcut({ key: 'A', modifiers: 'Control, Shift' }, 'settings');
  assert.deepEqual(current.sent.at(-1).args, { key: 'A', modifiers: 'Control, Shift', windowId: 'settings' });
  const events = shortcut.events({ bufferSize: 1 }); const request = current.sent.at(-1);
  assert.equal(request.endpoint, 'desktop.shortcuts.events');
  current.emit({ type: 'stream-item', id: request.id, sequence: '0', value: { state: 'Pressed' } });
  assert.deepEqual((await events.next()).value, { state: 'Pressed' });
  await shortcut.close();
  assert.ok(current.sent.some(frame => frame.type === 'cancel' && frame.id === request.id));
  assert.equal((await events.next()).done, true);
  current.client.dispose();
});

test('declarative tray menus, pointer capabilities and state updates use only their owned token', async () => {
  const current = host(request => request.endpoint === 'desktop.tray.create' ? { token: 'tray' }
    : request.endpoint === 'desktop.tray.interactionCapabilities'
      ? { pointerButtons: true, pointerTracking: false, keyboardActivation: true, clickMenuPolicy: true, eventCoordinates: true } : true);
  const tray = await current.api.createTray({ tooltip: 'Tray', menu: [{ id: 'item', text: 'Item' }], menuPolicy: 'PrimaryAndContext' });
  assert.deepEqual(current.sent.at(-1).args, { tooltip: 'Tray', menu: [{ id: 'item', text: 'Item' }], menuPolicy: 'PrimaryAndContext' });
  assert.equal((await tray.interactionCapabilities()).keyboardActivation, true);
  await tray.setMenuPolicy('None');
  assert.deepEqual(current.sent.at(-1).args, { token: 'tray', policy: 'None' });
  await tray.setMenuAttached(false); await tray.setMenuAttached(true);
  assert.deepEqual(current.sent.at(-1).args, { token: 'tray', attached: true });
  await tray.updateMenuItem('item', { text: 'Updated', checked: true });
  assert.deepEqual(current.sent.at(-1).args, { token: 'tray', itemId: 'item', text: 'Updated', checked: true });
  const pointer = tray.pointerEvents({ bufferSize: 1 }); const pointerRequest = current.sent.at(-1);
  const value = { kind: 'Click', position: { x: 1, y: 2 }, rectangle: null, button: 'Left', state: 'Released' };
  current.emit({ type: 'stream-item', id: pointerRequest.id, sequence: '0', value });
  assert.deepEqual((await pointer.next()).value, value);
  const menu = tray.menuEvents({ bufferSize: 1 }); const menuRequest = current.sent.at(-1);
  current.emit({ type: 'stream-item', id: menuRequest.id, sequence: '0', value: { itemId: 'item' } });
  assert.deepEqual((await menu.next()).value, { itemId: 'item' });
  await tray.close();
  assert.ok(current.sent.some(frame => frame.type === 'cancel' && frame.id === pointerRequest.id));
  assert.ok(current.sent.some(frame => frame.type === 'cancel' && frame.id === menuRequest.id));
  current.client.dispose();
});

test('menu popup queries capabilities and carries an allowed parent ID and physical anchor', async () => {
  const current = host(request => request.endpoint === 'desktop.menu.create' ? { token: 'menu' }
    : request.endpoint === 'desktop.menu.capabilities' ? { popup: true, applicationMenu: false } : true);
  const menu = await current.api.createMenu([{ id: 'item', text: 'Item' }]);
  assert.equal((await menu.capabilities()).popup, true);
  await menu.popup('settings', { x: 10, y: 20 });
  assert.deepEqual(current.sent.at(-1).args, { token: 'menu', windowId: 'settings', position: { x: 10, y: 20 } });
  await menu.close(); current.client.dispose();
});

test('pure path wrappers carry literal host-OS inputs and preserve resolution options', async () => {
  const current = host(request => request.endpoint.endsWith('isAbsolute') ? false
    : request.endpoint.endsWith('separators') ? { directory: '/', list: ':' } : 'host-result');
  const abort = new AbortController();
  assert.equal(await current.api.path.join(['a', '..', 'b'], { signal: abort.signal }), 'host-result');
  await current.api.path.resolve(['a', 'file']);
  await current.api.path.normalize('../a//b');
  await current.api.path.relative('a', 'a/b');
  await current.api.path.dirname('a/file.txt');
  await current.api.path.basename('a/file.txt', '.txt');
  await current.api.path.extname('a/file.txt');
  assert.equal(await current.api.path.isAbsolute('relative'), false);
  assert.deepEqual(await current.api.path.separators(), { directory: '/', list: ':' });
  assert.deepEqual(current.sent.map(request => [request.endpoint, request.args]), [
    ['desktop.path.join', { paths: ['a', '..', 'b'] }],
    ['desktop.path.resolve', { paths: ['a', 'file'] }],
    ['desktop.path.normalize', { path: '../a//b' }],
    ['desktop.path.relative', { from: 'a', to: 'a/b' }],
    ['desktop.path.dirname', { path: 'a/file.txt' }],
    ['desktop.path.basename', { path: 'a/file.txt', suffix: '.txt' }],
    ['desktop.path.extname', { path: 'a/file.txt' }],
    ['desktop.path.isAbsolute', { path: 'relative' }],
    ['desktop.path.separators', {}],
  ]);
  current.client.dispose();
});

test('native actions and application placement remain typed explicit menu operations', async () => {
  const current = host(request => request.endpoint === 'desktop.menu.create' ? { token: 'menu' }
    : request.endpoint === 'desktop.menu.capabilities' ? { popup: false, applicationMenu: true, supportedActions: ['None', 'Copy'] } : true);
  const menu = await current.api.createMenu([{ id: 'copy', text: 'Copy', action: 'Copy' }]);
  assert.equal(current.sent.at(-1).args.items[0].action, 'Copy');
  assert.deepEqual((await menu.capabilities()).supportedActions, ['None', 'Copy']);
  await menu.attachApplication();
  assert.deepEqual(current.sent.at(-1).args, { token: 'menu' });
  assert.equal(current.sent.at(-1).endpoint, 'desktop.menu.attachApplication');
  await menu.update('copy', { text: 'Paste', action: 'Paste' });
  assert.deepEqual(current.sent.at(-1).args, { token: 'menu', itemId: 'copy', text: 'Paste', action: 'Paste' });
  await menu.close(); current.client.dispose();
});

test('structural menu and tray edits carry only owner tokens and declarative current graphs', async () => {
  const current = host(request => request.endpoint.endsWith('.create') ? { token: request.endpoint } : true);
  const menu = await current.api.createMenu([{ id: 'submenu', text: 'Menu', children: [] }]);
  await menu.setItems([{ id: 'a', text: 'A' }], 'submenu');
  await menu.insert(1, [{ id: 'b', text: 'B' }], 'submenu');
  await menu.reorder(['b', 'a'], 'submenu');
  await menu.remove('a');
  assert.deepEqual(current.sent.slice(1).map(request => [request.endpoint, request.args]), [
    ['desktop.menu.setItems', { token: 'desktop.menu.create', parentId: 'submenu', items: [{ id: 'a', text: 'A' }] }],
    ['desktop.menu.insert', { token: 'desktop.menu.create', parentId: 'submenu', index: 1, items: [{ id: 'b', text: 'B' }] }],
    ['desktop.menu.reorder', { token: 'desktop.menu.create', parentId: 'submenu', itemIds: ['b', 'a'] }],
    ['desktop.menu.remove', { token: 'desktop.menu.create', itemId: 'a' }],
  ]);
  const tray = await current.api.createTray('Tray');
  await tray.setMenu([{ id: 'new', text: 'New', action: 'Quit' }]);
  assert.deepEqual(current.sent.at(-1).args, { token: 'desktop.tray.create', items: [{ id: 'new', text: 'New', action: 'Quit' }] });
  await tray.setMenu(null);
  assert.deepEqual(current.sent.at(-1).args, { token: 'desktop.tray.create', items: null });
  await menu.close(); await tray.close();
  assert.throws(() => menu.setItems([]), { code: 'disposed' });
  assert.throws(() => tray.setMenu([]), { code: 'disposed' });
  current.client.dispose();
});

test('notification sound, foreground and Linux icon options retain literal typed choices without guest identity or decoding', async () => {
  const current = host(() => ({ id: 'submitted' }));
  await current.api.notify({ title: 'Title', body: 'Body' });
  assert.deepEqual(current.sent.at(-1).args, { title: 'Title', body: 'Body' });
  await current.api.notify({ title: 'Named', body: 'Body', sound: 'Named', soundName: 'message-new-instant', iconName: 'dialog-information' });
  assert.deepEqual(current.sent.at(-1).args, { title: 'Named', body: 'Body', sound: 'Named', soundName: 'message-new-instant', iconName: 'dialog-information' });
  await current.api.notify({ title: 'Silent', body: 'Body', sound: 'Silent', foregroundPresentation: 'Silent' });
  assert.deepEqual(current.sent.at(-1).args, { title: 'Silent', body: 'Body', sound: 'Silent', foregroundPresentation: 'Silent' });
  const abort = new AbortController();
  assert.deepEqual(await current.api.notify({ title: 'Image', body: 'Body', imageToken: 'owned-image' }, { signal: abort.signal }), { id: 'submitted' });
  assert.deepEqual(current.sent.at(-1).args, { title: 'Image', body: 'Body', imageToken: 'owned-image' });
  assert.ok(current.sent.every(request => request.endpoint === 'desktop.notifications.send'
    && !Object.hasOwn(request.args, 'applicationId') && !Object.hasOwn(request.args, 'encodedIcon')));
  current.client.dispose();
});

test('creation focus policies and runtime focusability preserve explicit targets and nullable native state', async () => {
  const current = host(request => request.endpoint === 'desktop.window.create'
    ? { windowId: request.args.windowId, webViewId: `${request.args.windowId}:main` }
    : request.endpoint === 'desktop.webview.create' ? { windowId: 'main', webViewId: request.args.webViewId, isPrimary: false }
      : request.endpoint === 'desktop.window.info' ? { capabilities: WindowCapability.Focusable, snapshot: { focusable: null } } : true);
  await current.api.createWindow({ windowId: 'ordinary' });
  assert.deepEqual(current.sent.at(-1).args, { windowId: 'ordinary' });
  await current.api.createWindow({ windowId: 'background', initiallyFocused: false, focusable: false });
  assert.deepEqual(current.sent.at(-1).args, { windowId: 'background', initiallyFocused: false, focusable: false });
  const bounds = { x: 0, y: 0, width: 40, height: 30 };
  await current.api.createWebView({ webViewId: 'ordinary-pane', bounds });
  assert.deepEqual(current.sent.at(-1).args, { webViewId: 'ordinary-pane', bounds });
  await current.api.createWebView({ webViewId: 'focused-pane', bounds, initiallyFocused: true });
  assert.deepEqual(current.sent.at(-1).args, { webViewId: 'focused-pane', bounds, initiallyFocused: true });
  await current.api.window().setFocusable(false);
  assert.deepEqual(current.sent.at(-1).args, { value: false });
  await current.api.window('settings').setFocusable(true);
  assert.equal(current.sent.at(-1).endpoint, 'desktop.window.focusable');
  assert.deepEqual(current.sent.at(-1).args, { windowId: 'settings', value: true });
  assert.equal(WindowCapability.Focusable, 4096);
  assert.equal((await current.api.window().info()).snapshot.focusable, null);
  current.client.dispose();
});

test('About metadata and added native roles use owned tokens and explicit menu routes without automatic openers', async () => {
  const current = host(request => request.endpoint.endsWith('.create') ? { token: request.endpoint }
    : request.endpoint === 'desktop.menu.capabilities' ? { popup: true, applicationMenu: true, supportedActions: ['About', 'Fullscreen', 'Services', 'BringAllToFront'] } : true);
  const about = { name: 'App', version: '2', shortVersion: '2.0', authors: ['Author'], comments: 'Comment', copyright: 'Copyright',
    license: 'License', website: 'https://example.invalid/about', websiteLabel: 'Website', credits: '<b>plain credits</b>', iconToken: 'owned-icon' };
  const menu = await current.api.createMenu([{ id: 'about', text: 'About', action: 'About', imageToken: 'owned-icon', about }]);
  assert.deepEqual(current.sent.at(-1).args.items[0], { id: 'about', text: 'About', action: 'About', imageToken: 'owned-icon', about });
  assert.deepEqual((await menu.capabilities()).supportedActions, ['About', 'Fullscreen', 'Services', 'BringAllToFront']);
  await menu.update('about', { text: 'About updated', action: 'About', about: { ...about, iconToken: 'replacement-icon' } });
  assert.equal(current.sent.at(-1).args.about.iconToken, 'replacement-icon');
  await menu.setItems([{ id: 'fullscreen', action: 'Fullscreen' }, { id: 'services', action: 'Services' }, { id: 'front', action: 'BringAllToFront' }]);
  const tray = await current.api.createTray({ tooltip: 'Tray', menu: [{ id: 'about', action: 'About', about }] });
  await tray.updateMenuItem('about', { text: 'About updated', action: 'About', about });
  assert.deepEqual(current.sent.at(-1).args.about, about);
  assert.ok(current.sent.every(request => request.endpoint.startsWith('desktop.menu.') || request.endpoint.startsWith('desktop.tray.')));
  await menu.close(); await tray.close(); current.client.dispose();
});
