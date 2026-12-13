import { defineEndpoint, defineStreamEndpoint, defineBinaryEndpoint, DesktopError } from './index.js';
export const WindowInteractionCapability = Object.freeze({ CursorIcon: 1, CursorVisibility: 2, CursorPosition: 4,
    CursorGrab: 8, HitTest: 16, MoveDrag: 32, ResizeDrag: 64, Attention: 128, TaskbarProgress: 256,
    Badge: 512, Workspaces: 1024, TitleBar: 2048, Owner: 4096, CursorConfinementRequest: 8192 });
export const WebViewAppearanceCapability = Object.freeze({ UserAgent: 1, BackgroundColor: 2 });
export const WebViewPrintCapability = Object.freeze({ SystemDialog: 1, BrowserDialog: 2 });
export const WindowCapability = Object.freeze({ Position: 1, Minimize: 2, Maximize: 4, Fullscreen: 8,
    SizeConstraints: 16, Decorations: 32, Resizable: 64, AlwaysOnTop: 128, Enabled: 256,
    Effects: 512, Visibility: 1024, Focus: 2048, Focusable: 4096 });
export const WebViewCapability = Object.freeze({ History: 1, Zoom: 2, DevTools: 4, ChildViews: 8,
    Reparent: 16, PersistentProfiles: 32, EphemeralProfiles: 64, CloseDevTools: 128 });
export const DesktopCapability = Object.freeze({ Monitors: 1, ApplicationVisibility: 2, CurrentMonitor: 4, MonitorFromPoint: 8 });
export const BrowsingDataKind = Object.freeze({ Cookies: 1, Cache: 2, LocalStorage: 4, IndexedDb: 8, All: 15 });
/** Exact endpoint IDs for explicit backend grants. Defining these never grants permission. */
export const desktopEndpoints = Object.freeze({
    appInfo: defineEndpoint('desktop.app.info'),
    webviewGetFilePath: defineEndpoint('desktop.webview.getFilePath'),
    appWindows: defineEndpoint('desktop.app.windows'),
    appExit: defineEndpoint('desktop.app.exit'),
    appCapabilities: defineEndpoint('desktop.app.capabilities'),
    appMonitors: defineEndpoint('desktop.app.monitors'),
    appCurrentMonitor: defineEndpoint('desktop.app.currentMonitor'),
    appMonitorFromPoint: defineEndpoint('desktop.app.monitorFromPoint'),
    appShow: defineEndpoint('desktop.app.show'),
    appHide: defineEndpoint('desktop.app.hide'),
    appRestart: defineEndpoint('desktop.app.restart'),
    windowInfo: defineEndpoint('desktop.window.info'),
    windowCreate: defineEndpoint('desktop.window.create'),
    windowTitle: defineEndpoint('desktop.window.title'),
    windowSize: defineEndpoint('desktop.window.size'),
    windowClientSize: defineEndpoint('desktop.window.clientSize'),
    windowPosition: defineEndpoint('desktop.window.position'),
    windowState: defineEndpoint('desktop.window.state'),
    windowVisible: defineEndpoint('desktop.window.visible'),
    windowDecorated: defineEndpoint('desktop.window.decorated'),
    windowResizable: defineEndpoint('desktop.window.resizable'),
    windowTopmost: defineEndpoint('desktop.window.topmost'),
    windowEnabled: defineEndpoint('desktop.window.enabled'),
    windowFocusable: defineEndpoint('desktop.window.focusable'),
    windowConstraints: defineEndpoint('desktop.window.constraints'),
    windowEffect: defineEndpoint('desktop.window.effect'),
    windowCenter: defineEndpoint('desktop.window.center'),
    windowFocus: defineEndpoint('desktop.window.focus'),
    windowClose: defineEndpoint('desktop.window.close'),
    windowInteractionCapabilities: defineEndpoint('desktop.window.interactionCapabilities'),
    windowCursor: defineEndpoint('desktop.window.cursor'),
    windowCursorVisible: defineEndpoint('desktop.window.cursorVisible'),
    windowCursorPosition: defineEndpoint('desktop.window.cursorPosition'),
    windowCursorConfinement: defineStreamEndpoint('desktop.window.cursorConfinement'),
    windowCursorGrab: defineEndpoint('desktop.window.cursorGrab'),
    windowHitTest: defineEndpoint('desktop.window.hitTest'),
    windowMoveDrag: defineEndpoint('desktop.window.moveDrag'),
    windowResizeDrag: defineEndpoint('desktop.window.resizeDrag'),
    windowAttention: defineEndpoint('desktop.window.attention'),
    windowProgress: defineEndpoint('desktop.window.progress'),
    windowBadge: defineEndpoint('desktop.window.badge'),
    windowWorkspaces: defineEndpoint('desktop.window.workspaces'),
    windowTitleBar: defineEndpoint('desktop.window.titleBar'),
    windowOwner: defineEndpoint('desktop.window.owner'),
    windowEvents: defineStreamEndpoint('desktop.window.events'),
    webviewInfo: defineEndpoint('desktop.webview.info'),
    webviewNavigate: defineEndpoint('desktop.webview.navigate'),
    webviewReload: defineEndpoint('desktop.webview.reload'),
    webviewStop: defineEndpoint('desktop.webview.stop'),
    webviewBack: defineEndpoint('desktop.webview.back'),
    webviewForward: defineEndpoint('desktop.webview.forward'),
    webviewZoom: defineEndpoint('desktop.webview.zoom'),
    webviewDevtools: defineEndpoint('desktop.webview.devtools'),
    webviewBrowsingData: defineEndpoint('desktop.webview.browsingData'),
    webviewClearBrowsingData: defineEndpoint('desktop.webview.clearBrowsingData'),
    webviewPresentationCapabilities: defineEndpoint('desktop.webview.presentationCapabilities'),
    webviewUserAgent: defineEndpoint('desktop.webview.userAgent'),
    webviewBackground: defineEndpoint('desktop.webview.background'),
    webviewPrint: defineEndpoint('desktop.webview.print'),
    webviewList: defineEndpoint('desktop.webview.list'),
    webviewCreate: defineEndpoint('desktop.webview.create'),
    webviewBounds: defineEndpoint('desktop.webview.bounds'),
    webviewVisible: defineEndpoint('desktop.webview.visible'),
    webviewReparent: defineEndpoint('desktop.webview.reparent'),
    webviewClose: defineEndpoint('desktop.webview.close'),
    imageCreate: defineEndpoint('desktop.image.create'),
    imageDecode: defineEndpoint('desktop.image.decode'),
    serviceCapabilities: defineEndpoint('desktop.services.capabilities'),
    clipboardClear: defineEndpoint('desktop.clipboard.clear'),
    clipboardReadText: defineEndpoint('desktop.clipboard.readText'),
    clipboardReadHtml: defineEndpoint('desktop.clipboard.readHtml'),
    clipboardReadImage: defineEndpoint('desktop.clipboard.readImage'),
    clipboardWriteText: defineEndpoint('desktop.clipboard.writeText'),
    clipboardWriteHtml: defineEndpoint('desktop.clipboard.writeHtml'),
    clipboardWriteImage: defineEndpoint('desktop.clipboard.writeImage'),
    notificationsSend: defineEndpoint('desktop.notifications.send'),
    shortcutsRegister: defineEndpoint('desktop.shortcuts.register'),
    shortcutsEvents: defineStreamEndpoint('desktop.shortcuts.events'),
    imageInfo: defineEndpoint('desktop.image.info'),
    imagePixels: defineBinaryEndpoint('desktop.image.pixels'),
    resourceClose: defineEndpoint('desktop.resource.close'),
    pathDirectory: defineEndpoint('desktop.path.directory'),
    pathKnownDirectory: defineEndpoint('desktop.path.knownDirectory'),
    pathSeparators: defineEndpoint('desktop.path.separators'),
    pathJoin: defineEndpoint('desktop.path.join'),
    pathResolve: defineEndpoint('desktop.path.resolve'),
    pathNormalize: defineEndpoint('desktop.path.normalize'),
    pathRelative: defineEndpoint('desktop.path.relative'),
    pathDirname: defineEndpoint('desktop.path.dirname'),
    pathBasename: defineEndpoint('desktop.path.basename'),
    pathExtname: defineEndpoint('desktop.path.extname'),
    pathIsAbsolute: defineEndpoint('desktop.path.isAbsolute'),
    dialogMessage: defineEndpoint('desktop.dialog.message'),
    dialogFile: defineEndpoint('desktop.dialog.file'),
    eventsEmit: defineEndpoint('desktop.events.emit'),
    eventsListen: defineStreamEndpoint('desktop.events.listen'),
    menuCreate: defineEndpoint('desktop.menu.create'),
    menuSetItems: defineEndpoint('desktop.menu.setItems'),
    menuInsert: defineEndpoint('desktop.menu.insert'),
    menuRemove: defineEndpoint('desktop.menu.remove'),
    menuReorder: defineEndpoint('desktop.menu.reorder'),
    menuAttach: defineEndpoint('desktop.menu.attach'),
    menuDetach: defineEndpoint('desktop.menu.detach'),
    menuAttachApplication: defineEndpoint('desktop.menu.attachApplication'),
    menuUpdate: defineEndpoint('desktop.menu.update'),
    menuEvents: defineStreamEndpoint('desktop.menu.events'),
    menuCapabilities: defineEndpoint('desktop.menu.capabilities'),
    menuPopup: defineEndpoint('desktop.menu.popup'),
    trayCreate: defineEndpoint('desktop.tray.create'),
    trayUpdate: defineEndpoint('desktop.tray.update'),
    trayVisible: defineEndpoint('desktop.tray.visible'),
    trayImage: defineEndpoint('desktop.tray.image'),
    trayRectangle: defineEndpoint('desktop.tray.rectangle'),
    trayEvents: defineStreamEndpoint('desktop.tray.events'),
    trayInteractionCapabilities: defineEndpoint('desktop.tray.interactionCapabilities'),
    trayMenuPolicy: defineEndpoint('desktop.tray.menuPolicy'),
    trayMenuAttached: defineEndpoint('desktop.tray.menuAttached'),
    trayMenuUpdate: defineEndpoint('desktop.tray.menuUpdate'),
    traySetMenu: defineEndpoint('desktop.tray.setMenu'),
    trayPointerEvents: defineStreamEndpoint('desktop.tray.pointerEvents'),
    trayMenuEvents: defineStreamEndpoint('desktop.tray.menuEvents'),
});
const target = (windowId) => windowId === undefined ? {} : { windowId };
const webTarget = (selection) => typeof selection === 'string' ? { windowId: selection } : selection ?? {};
/** One document-owned subscription. Await ready before emitting an event that this listener must receive. */
export class EventSubscription {
    stream;
    name;
    scope;
    ready;
    closed = false;
    constructor(stream, name, scope) {
        this.stream = stream;
        this.name = name;
        this.scope = scope;
        this.ready = this.initialize();
        // The subscription may be cancelled without callers observing its readiness promise.
        void this.ready.catch(() => { });
    }
    async initialize() {
        const first = await this.stream.next();
        if (first.done)
            throw new DesktopError(this.closed ? 'cancelled' : 'protocol_error', 'The event subscription closed before registration.');
        if (first.value?.kind !== 'Ready' || first.value.event != null) {
            await this.stream.return?.();
            throw new DesktopError('protocol_error', 'The event subscription did not start with a readiness frame.');
        }
    }
    [Symbol.asyncIterator]() { return this; }
    async next() {
        if (this.closed)
            return { done: true, value: undefined };
        try {
            await this.ready;
        }
        catch (error) {
            if (this.closed)
                return { done: true, value: undefined };
            throw error;
        }
        if (this.closed)
            return { done: true, value: undefined };
        const item = await this.stream.next();
        if (item.done) {
            this.closed = true;
            return { done: true, value: undefined };
        }
        const event = item.value?.event;
        const route = event?.target;
        const validRoute = route && route.kind === this.scope && (route.kind === 'App' || route.kind === 'Window' && typeof route.windowId === 'string' && route.windowId.length > 0
            || route.kind === 'WebView' && typeof route.webViewId === 'string' && route.webViewId.length > 0);
        if (item.value?.kind !== 'Event' || !event || typeof event !== 'object'
            || event.name !== this.name || !Object.hasOwn(event, 'payload') || !validRoute) {
            await this.return();
            throw new DesktopError('protocol_error', 'The event subscription received an invalid event frame.');
        }
        return { done: false, value: event };
    }
    async return() {
        this.closed = true;
        await this.stream.return?.();
        return { done: true, value: undefined };
    }
    async throw(error) { await this.return(); throw error; }
    async unsubscribe() { await this.return(); }
}
function listenEvent(client, name, options = {}) {
    const scope = options.scope ?? 'Window';
    return new EventSubscription(client.stream(desktopEndpoints.eventsListen, { name, scope, once: options.once ?? false }, options), name, scope);
}
async function onceEvent(client, name, options = {}) {
    const subscription = listenEvent(client, name, { ...options, once: true });
    try {
        await subscription.ready;
        const item = await subscription.next();
        if (item.done)
            throw new DesktopError('event_closed', 'The subscription ended before receiving an event.');
        return item.value;
    }
    finally {
        await subscription.unsubscribe();
    }
}
/** A token is valid only in the document that created it, including when its value is copied. */
export class DesktopResource {
    client;
    token;
    closed = false;
    closing;
    streams = new Set();
    constructor(client, token) {
        this.client = client;
        this.token = token;
    }
    check() { if (this.closed)
        throw new DesktopError('disposed', 'The desktop resource was closed.'); }
    close(options) {
        if (this.closed)
            return Promise.resolve();
        return this.closing ??= this.closeCore(options).finally(() => { this.closing = undefined; });
    }
    async closeCore(options) {
        await this.client.invoke(desktopEndpoints.resourceClose, { token: this.token }, options);
        this.closed = true;
        await Promise.all([...this.streams].map(stream => stream.return?.()));
        this.streams.clear();
    }
    track(stream) {
        this.streams.add(stream);
        const release = () => this.streams.delete(stream);
        return {
            [Symbol.asyncIterator]() { return this; },
            async next() {
                try {
                    const item = await stream.next();
                    if (item.done)
                        release();
                    return item;
                }
                catch (error) {
                    release();
                    throw error;
                }
            },
            async return() {
                try {
                    return await stream.return?.() ?? { done: true, value: undefined };
                }
                finally {
                    release();
                }
            },
            async throw(error) {
                try {
                    if (stream.throw)
                        return await stream.throw(error);
                    throw error;
                }
                finally {
                    release();
                }
            },
        };
    }
}
export class DesktopImage extends DesktopResource {
    constructor(client, descriptor) {
        super(client, descriptor.token);
        this.width = descriptor.width;
        this.height = descriptor.height;
    }
    width;
    height;
    pixels(options) {
        this.check();
        return this.track(this.client.binary(desktopEndpoints.imagePixels, { token: this.token }, options));
    }
}
export class DesktopMenu extends DesktopResource {
    /** Replaces the root or one owned submenu in a single native transaction. */
    setItems(items, parentId, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuSetItems, { token: this.token, items, ...(parentId === undefined ? {} : { parentId }) }, options);
    }
    insert(index, items, parentId, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuInsert, { token: this.token, index, items, ...(parentId === undefined ? {} : { parentId }) }, options);
    }
    remove(itemId, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuRemove, { token: this.token, itemId }, options);
    }
    /** Each direct child ID must occur exactly once. */
    reorder(itemIds, parentId, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuReorder, { token: this.token, itemIds, ...(parentId === undefined ? {} : { parentId }) }, options);
    }
    capabilities(options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuCapabilities, { token: this.token }, options);
    }
    popup(windowId, position, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuPopup, { token: this.token, ...target(windowId), ...(position ? { position } : {}) }, options);
    }
    attach(windowId, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuAttach, { token: this.token, ...target(windowId) }, options);
    }
    /** Requires a host-configured source window and its separate endpoint grant. */
    attachApplication(options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuAttachApplication, { token: this.token }, options);
    }
    detach(options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuDetach, { token: this.token }, options);
    }
    update(itemId, state, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.menuUpdate, { token: this.token, itemId, ...state }, options);
    }
    events(options) {
        this.check();
        return this.track(this.client.stream(desktopEndpoints.menuEvents, { token: this.token }, options));
    }
}
export class DesktopShortcut extends DesktopResource {
    /** Release events are emitted only when the platform advertises globalHotkeyRelease. */
    events(options) {
        this.check();
        return this.track(this.client.stream(desktopEndpoints.shortcutsEvents, { token: this.token }, options));
    }
}
export class DesktopTray extends DesktopResource {
    /** Replaces the owned menu graph, or removes it with null. A pinned native popup can temporarily reject another replacement. */
    setMenu(items, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.traySetMenu, { token: this.token, items }, options);
    }
    interactionCapabilities(options) {
        this.check();
        return this.client.invoke(desktopEndpoints.trayInteractionCapabilities, { token: this.token }, options);
    }
    setMenuPolicy(policy, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.trayMenuPolicy, { token: this.token, policy }, options);
    }
    setMenuAttached(attached, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.trayMenuAttached, { token: this.token, attached }, options);
    }
    updateMenuItem(itemId, state, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.trayMenuUpdate, { token: this.token, itemId, ...state }, options);
    }
    pointerEvents(options) {
        this.check();
        return this.track(this.client.stream(desktopEndpoints.trayPointerEvents, { token: this.token }, options));
    }
    menuEvents(options) {
        this.check();
        return this.track(this.client.stream(desktopEndpoints.trayMenuEvents, { token: this.token }, options));
    }
    update(tooltip, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.trayUpdate, { token: this.token, tooltip }, options);
    }
    setVisible(visible, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.trayVisible, { token: this.token, visible }, options);
    }
    setImage(image, options) {
        this.check();
        return this.client.invoke(desktopEndpoints.trayImage, { token: this.token, imageToken: image.token }, options);
    }
    rectangle(options) {
        this.check();
        return this.client.invoke(desktopEndpoints.trayRectangle, { token: this.token }, options);
    }
    events(options) {
        this.check();
        return this.track(this.client.stream(desktopEndpoints.trayEvents, { token: this.token }, options));
    }
}
/** Native authority authenticates the caller; optional window IDs require backend allowlist grants. */
const selectedFiles = new WeakMap();
export function createDesktopApi(client) {
    const selections = selectedFiles.get(client) ?? new WeakMap();
    selectedFiles.set(client, selections);
    async function createTray(value, imageOrOptions, options) {
        const config = typeof value === 'string' ? { tooltip: value, image: imageOrOptions instanceof DesktopImage ? imageOrOptions : undefined } : value;
        const invokeOptions = typeof value === 'string' ? options : imageOrOptions;
        return new DesktopTray(client, (await client.invoke(desktopEndpoints.trayCreate, { tooltip: config.tooltip, ...(config.image ? { imageToken: config.image.token } : {}),
            ...('menu' in config ? { menu: config.menu } : {}), ...('menuPolicy' in config ? { menuPolicy: config.menuPolicy } : {}) }, invokeOptions)).token);
    }
    return {
        getFilePath: (file, options) => {
            if (file && 'kind' in file && file.kind === 'native-file') {
                const path = selections.get(file);
                if (options?.signal?.aborted)
                    return Promise.reject(new DesktopError('cancelled', 'The request was cancelled.'));
                return path === undefined ? Promise.reject(new DesktopError('file_path_unavailable', 'Unknown native file selection.')) : Promise.resolve(path);
            }
            return client.getFilePath(file, options);
        },
        app: {
            info: (options) => client.invoke(desktopEndpoints.appInfo, {}, options),
            windows: (options) => client.invoke(desktopEndpoints.appWindows, {}, options),
            exit: (options) => client.invoke(desktopEndpoints.appExit, {}, options),
            capabilities: (options) => client.invoke(desktopEndpoints.appCapabilities, {}, options),
            monitors: (options) => client.invoke(desktopEndpoints.appMonitors, {}, options),
            currentMonitor: (windowId, options) => client.invoke(desktopEndpoints.appCurrentMonitor, target(windowId), options),
            monitorFromPoint: (point, options) => client.invoke(desktopEndpoints.appMonitorFromPoint, { point }, options),
            show: (options) => client.invoke(desktopEndpoints.appShow, {}, options),
            hide: (options) => client.invoke(desktopEndpoints.appHide, {}, options),
            restart: (options) => client.invoke(desktopEndpoints.appRestart, {}, options),
        },
        /** Creates an application-owned window. Creator navigation does not close it or grant additional target access. */
        createWindow: (request, options) => client.invoke(desktopEndpoints.windowCreate, request, options),
        /** Lists views in the authenticated or explicitly allowed parent window. */
        webviews: (windowId, options) => client.invoke(desktopEndpoints.webviewList, target(windowId), options),
        /** Creates a parent-owned child. Closing its parent closes the child; creator navigation leaves it open. */
        createWebView: (request, options) => client.invoke(desktopEndpoints.webviewCreate, request, options),
        window: (windowId) => ({
            info: (options) => client.invoke(desktopEndpoints.windowInfo, target(windowId), options),
            setTitle: (title, options) => client.invoke(desktopEndpoints.windowTitle, { ...target(windowId), title }, options),
            setSize: (width, height, options) => client.invoke(desktopEndpoints.windowSize, { ...target(windowId), width, height }, options),
            setClientSize: (size, options) => client.invoke(desktopEndpoints.windowClientSize, { ...target(windowId), size }, options),
            setPosition: (position, options) => client.invoke(desktopEndpoints.windowPosition, { ...target(windowId), position }, options),
            setState: (state, options) => client.invoke(desktopEndpoints.windowState, { ...target(windowId), state }, options),
            setVisible: (value, options) => client.invoke(desktopEndpoints.windowVisible, { ...target(windowId), value }, options),
            setDecorated: (value, options) => client.invoke(desktopEndpoints.windowDecorated, { ...target(windowId), value }, options),
            setResizable: (value, options) => client.invoke(desktopEndpoints.windowResizable, { ...target(windowId), value }, options),
            setAlwaysOnTop: (value, options) => client.invoke(desktopEndpoints.windowTopmost, { ...target(windowId), value }, options),
            setEnabled: (value, options) => client.invoke(desktopEndpoints.windowEnabled, { ...target(windowId), value }, options),
            /** Controls future focus acquisition independently of enabled state; it does not force blur. */
            setFocusable: (value, options) => client.invoke(desktopEndpoints.windowFocusable, { ...target(windowId), value }, options),
            setConstraints: (constraints, options) => client.invoke(desktopEndpoints.windowConstraints, { ...target(windowId), constraints }, options),
            setEffect: (effect, options) => client.invoke(desktopEndpoints.windowEffect, { ...target(windowId), effect }, options),
            center: (options) => client.invoke(desktopEndpoints.windowCenter, target(windowId), options),
            focus: (options) => client.invoke(desktopEndpoints.windowFocus, target(windowId), options),
            close: (options) => client.invoke(desktopEndpoints.windowClose, target(windowId), options),
            interactionCapabilities: (options) => client.invoke(desktopEndpoints.windowInteractionCapabilities, target(windowId), options),
            setCursor: (icon, options) => client.invoke(desktopEndpoints.windowCursor, { ...target(windowId), icon }, options),
            setCursorVisible: (value, options) => client.invoke(desktopEndpoints.windowCursorVisible, { ...target(windowId), value }, options),
            setCursorPosition: (position, options) => client.invoke(desktopEndpoints.windowCursorPosition, { ...target(windowId), position }, options),
            requestCursorConfinement: (options) => client.stream(desktopEndpoints.windowCursorConfinement, target(windowId), options),
            setCursorGrab: (mode, options) => client.invoke(desktopEndpoints.windowCursorGrab, { ...target(windowId), mode }, options),
            setHitTestVisible: (value, options) => client.invoke(desktopEndpoints.windowHitTest, { ...target(windowId), value }, options),
            beginMoveDrag: (options) => client.invoke(desktopEndpoints.windowMoveDrag, target(windowId), options),
            beginResizeDrag: (edge, options) => client.invoke(desktopEndpoints.windowResizeDrag, { ...target(windowId), edge }, options),
            setAttention: (kind, requested, options) => client.invoke(desktopEndpoints.windowAttention, { ...target(windowId), kind, requested }, options),
            setTaskbarProgress: (progress, options) => client.invoke(desktopEndpoints.windowProgress, { ...target(windowId), progress }, options),
            setBadge: (text, options) => client.invoke(desktopEndpoints.windowBadge, { ...target(windowId), text }, options),
            setVisibleOnAllWorkspaces: (value, options) => client.invoke(desktopEndpoints.windowWorkspaces, { ...target(windowId), value }, options),
            setTitleBarStyle: (style, options) => client.invoke(desktopEndpoints.windowTitleBar, { ...target(windowId), style }, options),
            setOwner: (ownerWindowId, options) => client.invoke(desktopEndpoints.windowOwner, { ...target(windowId), ownerWindowId }, options),
            events: (options) => client.stream(desktopEndpoints.windowEvents, target(windowId), options),
        }),
        webview: (selection) => ({
            setBounds: (bounds, options) => client.invoke(desktopEndpoints.webviewBounds, { ...webTarget(selection), bounds }, options),
            setVisible: (value, options) => client.invoke(desktopEndpoints.webviewVisible, { ...webTarget(selection), value }, options),
            reparent: (destinationWindowId, bounds, options) => client.invoke(desktopEndpoints.webviewReparent, { ...webTarget(selection), destinationWindowId, bounds }, options),
            close: (options) => client.invoke(desktopEndpoints.webviewClose, webTarget(selection), options),
            info: (options) => client.invoke(desktopEndpoints.webviewInfo, webTarget(selection), options),
            navigate: (url, options) => client.invoke(desktopEndpoints.webviewNavigate, { ...webTarget(selection), url }, options),
            reload: (options) => client.invoke(desktopEndpoints.webviewReload, webTarget(selection), options),
            stop: (options) => client.invoke(desktopEndpoints.webviewStop, webTarget(selection), options),
            back: (options) => client.invoke(desktopEndpoints.webviewBack, webTarget(selection), options),
            forward: (options) => client.invoke(desktopEndpoints.webviewForward, webTarget(selection), options),
            setZoom: (factor, options) => client.invoke(desktopEndpoints.webviewZoom, { ...webTarget(selection), factor }, options),
            setDevTools: (value, options) => client.invoke(desktopEndpoints.webviewDevtools, { ...webTarget(selection), value }, options),
            browsingData: (options) => client.invoke(desktopEndpoints.webviewBrowsingData, webTarget(selection), options),
            /** Deletes data in this browser context, including any explicitly shared-context views. */
            clearBrowsingData: (kinds, options) => client.invoke(desktopEndpoints.webviewClearBrowsingData, { ...webTarget(selection), kinds }, options),
            presentationCapabilities: (options) => client.invoke(desktopEndpoints.webviewPresentationCapabilities, webTarget(selection), options),
            setUserAgent: (userAgent, options) => client.invoke(desktopEndpoints.webviewUserAgent, { ...webTarget(selection), userAgent }, options),
            setBackgroundColor: (color, options) => client.invoke(desktopEndpoints.webviewBackground, { ...webTarget(selection), color }, options),
            /** Submits a native print-dialog request; completion does not assert that printing occurred. */
            print: (dialog = 'System', options) => client.invoke(desktopEndpoints.webviewPrint, { ...webTarget(selection), dialog }, options),
        }),
        events: {
            listen: (name, options) => listenEvent(client, name, options),
            once: (name, options) => onceEvent(client, name, options),
            /** App targets fan out only to explicitly authorized subscriptions; delivered is the actual recipient count. */
            emit: (name, payload, destination = { kind: 'Window' }, options) => client.invoke(desktopEndpoints.eventsEmit, { name, payload, target: destination }, options),
        },
        directory: async (directory, options) => (await client.invoke(desktopEndpoints.pathDirectory, { directory }, options)).path,
        knownDirectory: async (directory, options) => (await client.invoke(desktopEndpoints.pathKnownDirectory, { directory }, options)).path,
        /** Pure host-OS path syntax. These operations never grant filesystem access. */
        path: {
            separators: (options) => client.invoke(desktopEndpoints.pathSeparators, {}, options),
            join: (paths, options) => client.invoke(desktopEndpoints.pathJoin, { paths }, options),
            /** Resolves against the stable base selected by the host, defaulting to the executable directory. */
            resolve: (paths, options) => client.invoke(desktopEndpoints.pathResolve, { paths }, options),
            normalize: (path, options) => client.invoke(desktopEndpoints.pathNormalize, { path }, options),
            relative: (from, to, options) => client.invoke(desktopEndpoints.pathRelative, { from, to }, options),
            dirname: (path, options) => client.invoke(desktopEndpoints.pathDirname, { path }, options),
            basename: (path, suffix, options) => client.invoke(desktopEndpoints.pathBasename, { path, ...(suffix === undefined ? {} : { suffix }) }, options),
            /** The extension includes its leading dot, following .NET Path.GetExtension. */
            extname: (path, options) => client.invoke(desktopEndpoints.pathExtname, { path }, options),
            isAbsolute: (path, options) => client.invoke(desktopEndpoints.pathIsAbsolute, { path }, options),
        },
        capabilities: (options) => client.invoke(desktopEndpoints.serviceCapabilities, {}, options),
        clipboard: {
            clear: (options) => client.invoke(desktopEndpoints.clipboardClear, {}, options),
            readText: (options) => client.invoke(desktopEndpoints.clipboardReadText, {}, options),
            readHtml: (options) => client.invoke(desktopEndpoints.clipboardReadHtml, {}, options),
            readImage: async (options) => {
                const descriptor = await client.invoke(desktopEndpoints.clipboardReadImage, {}, options);
                return descriptor === null ? null : new DesktopImage(client, descriptor);
            },
            writeText: (text, options) => client.invoke(desktopEndpoints.clipboardWriteText, { text }, options),
            writeHtml: (text, options) => client.invoke(desktopEndpoints.clipboardWriteHtml, { text }, options),
            writeImage: (image, options) => client.invoke(desktopEndpoints.clipboardWriteImage, { token: image.token }, options),
        },
        /** A receipt confirms OS submission, not visible delivery. Application identity is configured by the host. */
        /** Receipt confirms submission. Sound/theme names are bounded tokens; Linux image icons use owned resources up to 256 by 256 pixels. */
        notify: (notification, options) => client.invoke(desktopEndpoints.notificationsSend, notification, options),
        registerShortcut: async (shortcut, windowId, options) => new DesktopShortcut(client, (await client.invoke(desktopEndpoints.shortcutsRegister, { ...shortcut, ...target(windowId) }, options)).token),
        dialog: {
            async selectFiles(dialog, windowId, options) {
                if (dialog.kind !== 'OpenFile' && dialog.kind !== 'OpenFiles')
                    throw new DesktopError('invalid_args', 'Select files only.');
                const result = await client.invoke(desktopEndpoints.dialogFile, { ...target(windowId), options: dialog }, options);
                if (result.outcome !== 'Accepted')
                    return [];
                return result.paths.map(path => {
                    const selection = Object.freeze({ kind: 'native-file', name: path.split(/[\\/]/).pop() });
                    selections.set(selection, path);
                    return selection;
                });
            },
            message: (dialog, windowId, options) => client.invoke(desktopEndpoints.dialogMessage, { ...target(windowId), options: dialog }, options),
            file: (dialog, windowId, options) => client.invoke(desktopEndpoints.dialogFile, { ...target(windowId), options: dialog }, options),
        },
        createImage: async (width, height, rgba, options) => {
            if (rgba.length > 512 * 1024 || !Number.isInteger(width) || !Number.isInteger(height)
                || width <= 0 || height <= 0 || width * height * 4 !== rgba.length)
                throw new DesktopError('invalid_args', 'RGBA dimensions are invalid or exceed 512 KiB.');
            let binary = '';
            for (const byte of rgba)
                binary += String.fromCharCode(byte);
            return new DesktopImage(client, await client.invoke(desktopEndpoints.imageCreate, { width, height, rgba: btoa(binary) }, options));
        },
        decodeImage: async (encoded, options) => {
            if (encoded.length > 512 * 1024)
                throw new DesktopError('invalid_args', 'Encoded image data exceeds 512 KiB.');
            let binary = '';
            for (const byte of encoded)
                binary += String.fromCharCode(byte);
            return new DesktopImage(client, await client.invoke(desktopEndpoints.imageDecode, { encoded: btoa(binary) }, options));
        },
        createMenu: async (items, options) => new DesktopMenu(client, (await client.invoke(desktopEndpoints.menuCreate, { items }, options)).token),
        createTray,
    };
}
export function toPhysical(value, scale) {
    if (!Number.isFinite(value) || !Number.isFinite(scale) || scale <= 0)
        throw new DesktopError('invalid_args', 'DPI coordinates require finite values and a positive scale.');
    const scaled = value * scale;
    const result = Math.sign(scaled) * Math.round(Math.abs(scaled));
    if (!Number.isSafeInteger(result) || result < -2147483648 || result > 2147483647)
        throw new DesktopError('invalid_args', 'The physical coordinate exceeds a 32-bit integer.');
    return result;
}
export function toLogical(value, scale) {
    if (!Number.isFinite(value) || !Number.isFinite(scale) || scale <= 0)
        throw new DesktopError('invalid_args', 'DPI coordinates require finite values and a positive scale.');
    return value / scale;
}
