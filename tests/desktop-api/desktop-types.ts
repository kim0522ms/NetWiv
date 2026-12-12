import { createDesktopApi, createDesktopClient, type MenuAction, type MenuCapabilities, type AboutMetadata } from '@netwiv/desktop';

const desktop = createDesktopApi(createDesktopClient());
const filePath: Promise<string> = desktop.getFilePath(new File([], 'test.txt'));
const progress = desktop.events.listen<{ completed: number }>('progress');
progress.next().then(item => { if (!item.done) item.value.payload.completed.toFixed(); });
void filePath;
const path: Promise<string> = desktop.path.resolve(['folder', 'file.txt']);
const relative: Promise<string> = desktop.path.relative('folder', 'folder/file.txt');
const absolute: Promise<boolean> = desktop.path.isAbsolute('folder');
void path; void relative; void absolute;
// @ts-expect-error A guest cannot choose the trusted resolution base.
desktop.path.resolve(['file'], { baseDirectory: 'forged' });
// @ts-expect-error Path fragments must be strings.
desktop.path.join([123]);
const role: MenuAction = 'Copy';
const menu = await desktop.createMenu([{ id: 'edit', children: [{ id: 'copy', text: 'Copy', action: role }] }]);
const capabilities: MenuCapabilities = await menu.capabilities();
void capabilities;
await menu.attachApplication();
await menu.setItems([{ id: 'paste', text: 'Paste', action: 'Paste' }], 'edit');
await menu.insert(0, [{ id: 'undo', action: 'Undo' }], 'edit');
await menu.reorder(['paste', 'undo'], 'edit');
await menu.remove('undo');
// @ts-expect-error Native menu actions use the supported semantic enum.
await menu.update('paste', { text: 'Invalid', action: 'ExecuteShell' });
// @ts-expect-error Reorder contains IDs rather than native handles.
await menu.reorder([42]);
const tray = await desktop.createTray('Tray');
await tray.setMenu([{ id: 'quit', action: 'Quit' }]);
await tray.setMenu(null);
// @ts-expect-error Tray graph replacement accepts declarative items, not another resource token.
await tray.setMenu(menu);
await desktop.knownDirectory('Executable');
await desktop.knownDirectory('Font');
await desktop.notify({ title: 'Default', body: 'Body' });
await desktop.notify({ title: 'Named', body: 'Body', sound: 'Named', soundName: 'Notification.Default' });
await desktop.notify({ title: 'Silent', body: 'Body', sound: 'Silent', foregroundPresentation: 'Silent' });
await desktop.notify({ title: 'Linux theme', body: 'Body', iconName: 'dialog-information' });
await desktop.notify({ title: 'Linux pixels', body: 'Body', imageToken: 'owned-image' });
// @ts-expect-error Named notification sound requires its bounded name.
await desktop.notify({ title: 'Missing name', body: 'Body', sound: 'Named' });
// @ts-expect-error Default and silent notification sound do not accept a named resource.
await desktop.notify({ title: 'Invalid mode', body: 'Body', sound: 'Silent', soundName: 'notification' });
// @ts-expect-error Notification icons are mutually exclusive.
await desktop.notify({ title: 'Two icons', body: 'Body', iconName: 'dialog-information', imageToken: 'owned-image' });
// @ts-expect-error A notification request cannot authorize external file access.
await desktop.notify({ title: 'Path', body: 'Body', iconPath: 'outside.png' });
// @ts-expect-error The application identity belongs to the trusted host.
await desktop.notify({ title: 'Identity', body: 'Body', applicationId: 'forged' });
await desktop.createWindow({ windowId: 'background', initiallyFocused: false, focusable: false });
await desktop.createWebView({ webViewId: 'focused-pane', bounds: { x: 0, y: 0, width: 20, height: 20 }, initiallyFocused: true });
await desktop.window().setFocusable(false);
await desktop.window('settings').setFocusable(true);
const observedFocusable: boolean | null = (await desktop.window().info()).snapshot.focusable;
void observedFocusable;
// @ts-expect-error Native focusability can be unreported.
const claimedFocusable: boolean = (await desktop.window().info()).snapshot.focusable;
void claimedFocusable;
// @ts-expect-error Creation focus policy fields require booleans.
await desktop.createWindow({ windowId: 'invalid', initiallyFocused: 'false' });
// @ts-expect-error Runtime focusability requires a boolean.
await desktop.window().setFocusable(1);
// @ts-expect-error Child views can request one-time focus, not change parent focusability.
await desktop.createWebView({ webViewId: 'invalid-child', bounds: { x: 0, y: 0, width: 20, height: 20 }, focusable: false });
const about: AboutMetadata = { name: 'App', version: '2', shortVersion: '2.0', authors: ['Author'], comments: 'Comment', copyright: 'Copyright',
  license: 'License', website: 'https://example.invalid/about', websiteLabel: 'Website', credits: 'Plain credits', iconToken: 'owned-image' };
await desktop.createMenu([{ id: 'about', action: 'About', about }]);
await menu.update('about', { text: 'About', action: 'About', about });
await tray.updateMenuItem('about', { text: 'About', action: 'About', about });
await tray.setMenu([{ id: 'fullscreen', action: 'Fullscreen' }, { id: 'services', action: 'Services' }, { id: 'front', action: 'BringAllToFront' }]);
// @ts-expect-error Metadata is accepted only with the About role.
await desktop.createMenu([{ id: 'ordinary', about }]);
// @ts-expect-error A non-About role cannot carry About metadata.
await menu.update('copy', { text: 'Copy', action: 'Copy', about });
// @ts-expect-error Guest About icons use opaque document-owned tokens, never raw native pixels.
await desktop.createMenu([{ id: 'about', action: 'About', about: { icon: new Uint8Array(4) } }]);
// @ts-expect-error About authors are immutable string data.
about.authors?.push('forged');
// @ts-expect-error Native pointers are not About metadata.
await menu.update('about', { text: 'About', action: 'About', about: { nativeHandle: 42 } });
