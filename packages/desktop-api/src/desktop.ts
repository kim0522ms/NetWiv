import { defineEndpoint, defineStreamEndpoint, defineBinaryEndpoint, DesktopClient, DesktopError,
  type InvokeOptions, type StreamOptions } from './index.js';

export interface LogicalSize { readonly width: number; readonly height: number }
export interface LogicalRect extends LogicalSize { readonly x: number; readonly y: number }
export interface PhysicalPoint { readonly x: number; readonly y: number }
export interface PhysicalSize { readonly width: number; readonly height: number }
export type WindowState = 'Normal' | 'Minimized' | 'Maximized' | 'Fullscreen';
export type WindowEffect = 'None' | 'Blur' | 'Acrylic' | 'Mica';
export type CursorIcon = 'Default' | 'Pointer' | 'Text' | 'Crosshair' | 'Move' | 'Wait' | 'Help' | 'NotAllowed'
  | 'ResizeHorizontal' | 'ResizeVertical' | 'ResizeNorthWestSouthEast' | 'ResizeNorthEastSouthWest' | 'Grab' | 'Grabbing';
export type CursorConfinementState = 'Pending' | 'Active' | 'Released';
export type CursorGrabMode = 'None' | 'Confined' | 'Locked';
export type ResizeEdge = 'Left' | 'Top' | 'Right' | 'Bottom' | 'TopLeft' | 'TopRight' | 'BottomLeft' | 'BottomRight';
export type UserAttentionKind = 'Informational' | 'Critical';
export type WindowTitleBarStyle = 'Default' | 'Hidden' | 'Overlay';
export interface TaskbarProgress { readonly state: 'None' | 'Normal' | 'Indeterminate' | 'Paused' | 'Error'; readonly value?: number }
export interface RgbaColor { readonly red: number; readonly green: number; readonly blue: number; readonly alpha?: number }
export type WebViewPrintDialog = 'System' | 'Browser';
export interface WebViewPresentationInfo { readonly appearance: number; readonly printing: number }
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
export interface DesktopMonitor {
  readonly id: string; readonly position: PhysicalPoint; readonly size: PhysicalSize;
  readonly workAreaPosition: PhysicalPoint; readonly workAreaSize: PhysicalSize;
  readonly scaleFactor: number; readonly primary: boolean;
}
export interface EnvironmentInfo { readonly capabilities: number; readonly canRestart: boolean }
export interface TrayRectangle { readonly position: PhysicalPoint; readonly size: PhysicalSize }
export type TrayMenuPolicy = 'ContextOnly' | 'PrimaryAndContext' | 'None';
export interface TrayInteractionCapabilities {
  readonly pointerButtons: boolean; readonly pointerTracking: boolean; readonly keyboardActivation: boolean;
  readonly clickMenuPolicy: boolean; readonly eventCoordinates: boolean;
}
export interface TrayPointerEvent {
  readonly kind: 'Click' | 'DoubleClick' | 'Enter' | 'Move' | 'Leave' | 'KeyboardActivate' | 'ContextMenu';
  readonly position: PhysicalPoint; readonly rectangle: TrayRectangle | null;
  readonly button: 'None' | 'Left' | 'Right' | 'Middle'; readonly state: 'None' | 'Pressed' | 'Released';
}
export interface WindowSnapshot {
  readonly position: PhysicalPoint | null;
  readonly outerSize: LogicalSize;
  readonly clientSize: LogicalSize;
  readonly scaleFactor: number;
  readonly state: WindowState;
  readonly visible: boolean;
  readonly focused: boolean;
  readonly decorated: boolean;
  readonly resizable: boolean;
  readonly alwaysOnTop: boolean;
  readonly enabled: boolean;
  /** Native focus-acquisition policy; null when the backend does not report it. */
  readonly focusable: boolean | null;
}
export interface WindowEvent {
  readonly kind: 'GeometryChanged' | 'ScaleChanged' | 'StateChanged' | 'FocusChanged' | 'VisibilityChanged';
  readonly snapshot: WindowSnapshot;
}
export interface WindowSizeConstraints { readonly minimum?: LogicalSize | null; readonly maximum?: LogicalSize | null }
export interface WebViewSnapshot {
  readonly source: string | null;
  readonly loading: boolean;
  readonly canGoBack: boolean;
  readonly canGoForward: boolean;
  readonly zoomFactor: number;
  readonly devToolsOpen: boolean | null;
}
export interface AppInfo { readonly name: string; readonly version: string; readonly windowId: string }
export interface ServiceCapabilities {
  readonly menus: boolean; readonly menuAccelerators: boolean; readonly tray: boolean;
  readonly globalHotkeyActivation: boolean; readonly globalHotkeyRelease: boolean;
  readonly clipboardText: boolean; readonly clipboardHtml: boolean; readonly clipboardImage: boolean;
  readonly clipboardClear: boolean;
  readonly fileDialogs: boolean; readonly messageDialogs: boolean; readonly notifications: boolean;
  readonly imageDecoding: boolean; readonly paths: boolean;
}
export interface WindowInfo { readonly capabilities: number; readonly snapshot: WindowSnapshot }
export interface WebViewInfo { readonly capabilities: number; readonly snapshot: WebViewSnapshot }
export type WebViewTarget = { readonly windowId?: string; readonly webViewId?: never }
  | { readonly webViewId: string; readonly windowId?: never };
export interface WindowCreateOptions {
  readonly windowId: string; readonly title?: string; readonly width?: number; readonly height?: number;
  readonly url?: string; readonly visible?: boolean;
  readonly initiallyFocused?: boolean; readonly focusable?: boolean;
}
export interface CreatedWindow { readonly windowId: string; readonly webViewId: string }
export interface WebViewIdentity extends CreatedWindow { readonly isPrimary: boolean }
export interface WebViewCreateOptions {
  readonly webViewId: string; readonly bounds: LogicalRect; readonly windowId?: string; readonly url?: string;
  /** One-time focus entry into an already eligible parent. Defaults to false. */
  readonly initiallyFocused?: boolean;
}
export type JsonValue = null | boolean | number | string | readonly JsonValue[] | { readonly [key: string]: JsonValue };
export type EventScope = 'App' | 'Window' | 'WebView';
export type EventTarget = { readonly kind: 'App' }
  | { readonly kind: 'Window'; readonly windowId?: string }
  | { readonly kind: 'WebView'; readonly webViewId?: string };
export type ResolvedEventTarget = { readonly kind: 'App' }
  | { readonly kind: 'Window'; readonly windowId: string }
  | { readonly kind: 'WebView'; readonly webViewId: string };
export interface GuestEvent<T = JsonValue> { readonly name: string; readonly payload: T; readonly target: ResolvedEventTarget }
export interface EventDispatchResult { readonly delivered: number }
export interface EventListenOptions extends StreamOptions { readonly scope?: EventScope; readonly once?: boolean }
interface EventStreamFrame { readonly kind: 'Ready' | 'Event'; readonly event: GuestEvent | null }
export type DirectoryKind = 'config' | 'data' | 'cache' | 'runtime' | 'resources';
export type KnownDirectoryKind = 'Home' | 'Desktop' | 'Documents' | 'Downloads' | 'Music' | 'Pictures' | 'Videos'
  | 'LocalData' | 'RoamingData' | 'Config' | 'Data' | 'Cache' | 'Runtime' | 'Resources' | 'Temp' | 'Public' | 'Templates' | 'AppLog' | 'Executable' | 'Font';
export interface MessageDialogOptions {
  readonly title: string;
  readonly message: string;
  readonly buttons?: 'Ok' | 'OkCancel' | 'YesNo' | 'YesNoCancel';
  readonly icon?: 'None' | 'Information' | 'Warning' | 'Error';
  readonly okLabel?: string | null;
  readonly cancelLabel?: string | null;
  readonly yesLabel?: string | null;
  readonly noLabel?: string | null;
}
export type MessageDialogResult = 'Ok' | 'Cancel' | 'Yes' | 'No';
export interface FileDialogOptions {
  readonly kind: 'OpenFile' | 'OpenFiles' | 'OpenFolder' | 'OpenFolders' | 'SaveFile';
  readonly title?: string | null;
  readonly initialDirectory?: string | null;
  readonly suggestedFileName?: string | null;
  readonly filters?: readonly { readonly name: string; readonly extensions: readonly string[] }[];
}
/** Identity of a native picker result. It conveys no file read or write permissions. */
export interface SelectedFile { readonly name: string; readonly kind: 'native-file' }
export interface FileDialogResult { readonly outcome: 'Accepted' | 'CancelledByUser'; readonly paths: readonly string[] }
export type NotificationSound = 'Default' | 'Silent' | 'Named';
export type NotificationForegroundPresentation = 'Banner' | 'Silent';
export type NotificationOptions = {
  readonly title: string; readonly body: string;
  /** macOS foreground presentation. Nondefault values fail on other platforms. */
  readonly foregroundPresentation?: NotificationForegroundPresentation;
} & ({ readonly sound?: 'Default' | 'Silent'; readonly soundName?: never }
  | { readonly sound: 'Named'; readonly soundName: string })
  & ({ readonly iconName?: string; readonly imageToken?: never }
    | { readonly imageToken: string; readonly iconName?: never });
export type ShortcutKey = 'A' | 'B' | 'C' | 'D' | 'E' | 'F' | 'G' | 'H' | 'I' | 'J' | 'K' | 'L' | 'M'
  | 'N' | 'O' | 'P' | 'Q' | 'R' | 'S' | 'T' | 'U' | 'V' | 'W' | 'X' | 'Y' | 'Z'
  | 'D0' | 'D1' | 'D2' | 'D3' | 'D4' | 'D5' | 'D6' | 'D7' | 'D8' | 'D9'
  | `F${1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 9 | 10 | 11 | 12 | 13 | 14 | 15 | 16 | 17 | 18 | 19 | 20 | 21 | 22 | 23 | 24}`
  | 'Enter' | 'Escape' | 'Tab' | 'Space' | 'Backspace' | 'Delete' | 'Insert' | 'Home' | 'End' | 'PageUp'
  | 'PageDown' | 'Left' | 'Right' | 'Up' | 'Down' | 'Minus' | 'Equal' | 'LeftBracket' | 'RightBracket'
  | 'Backslash' | 'Semicolon' | 'Quote' | 'Comma' | 'Period' | 'Slash' | 'Backquote';
export interface MenuShortcut { readonly key: ShortcutKey; readonly modifiers: string }
export type MenuAction = 'None' | 'Undo' | 'Redo' | 'Cut' | 'Copy' | 'Paste' | 'SelectAll' | 'About'
  | 'Hide' | 'HideOthers' | 'ShowAll' | 'Quit' | 'Minimize' | 'Maximize' | 'Restore' | 'CloseWindow'
  | 'Fullscreen' | 'Services' | 'BringAllToFront';
export interface MenuCapabilities { readonly popup: boolean; readonly applicationMenu: boolean; readonly supportedActions: readonly MenuAction[] }
export interface AboutMetadata {
  readonly name?: string | null; readonly version?: string | null; readonly shortVersion?: string | null;
  readonly authors?: readonly string[]; readonly comments?: string | null; readonly copyright?: string | null;
  readonly license?: string | null; readonly website?: string | null; readonly websiteLabel?: string | null;
  /** Plain text, never interpreted as markup or script. */
  readonly credits?: string | null;
  /** An image resource owned by this exact document, at most 256 by 256 pixels. */
  readonly iconToken?: string | null;
}
type MenuActionOptions = { readonly action: 'About'; readonly about?: AboutMetadata | null }
  | { readonly action?: Exclude<MenuAction, 'About'>; readonly about?: never };
export type MenuItem = {
  readonly id: string;
  readonly text?: string;
  readonly enabled?: boolean;
  readonly checked?: boolean; readonly checkOnActivate?: boolean;
  readonly separator?: boolean;
  readonly shortcut?: MenuShortcut | null;
  readonly imageToken?: string | null;
  readonly children?: readonly MenuItem[];
} & MenuActionOptions;
export type MenuItemState = {
  readonly text: string; readonly enabled?: boolean; readonly checked?: boolean; readonly checkOnActivate?: boolean;
  readonly shortcut?: MenuShortcut | null; readonly imageToken?: string | null;
} & MenuActionOptions;
export interface TrayCreateOptions {
  readonly tooltip: string; readonly image?: DesktopImage; readonly menu?: readonly MenuItem[]; readonly menuPolicy?: TrayMenuPolicy;
}
interface Target { readonly windowId?: string }
interface Token { readonly token: string }
interface ImageDescriptor extends Token { readonly width: number; readonly height: number }

/** Exact endpoint IDs for explicit backend grants. Defining these never grants permission. */
export const desktopEndpoints = Object.freeze({
  appInfo: defineEndpoint<Record<string, never>, AppInfo>('desktop.app.info'),
  webviewGetFilePath: defineEndpoint<Record<string, never>, string>('desktop.webview.getFilePath'),
  appWindows: defineEndpoint<Record<string, never>, string[]>('desktop.app.windows'),
  appExit: defineEndpoint<Record<string, never>, boolean>('desktop.app.exit'),
  appCapabilities: defineEndpoint<Record<string, never>, EnvironmentInfo>('desktop.app.capabilities'),
  appMonitors: defineEndpoint<Record<string, never>, DesktopMonitor[]>('desktop.app.monitors'),
  appCurrentMonitor: defineEndpoint<Target, DesktopMonitor | null>('desktop.app.currentMonitor'),
  appMonitorFromPoint: defineEndpoint<{ point: PhysicalPoint }, DesktopMonitor | null>('desktop.app.monitorFromPoint'),
  appShow: defineEndpoint<Record<string, never>, boolean>('desktop.app.show'),
  appHide: defineEndpoint<Record<string, never>, boolean>('desktop.app.hide'),
  appRestart: defineEndpoint<Record<string, never>, boolean>('desktop.app.restart'),
  windowInfo: defineEndpoint<Target, WindowInfo>('desktop.window.info'),
  windowCreate: defineEndpoint<WindowCreateOptions, CreatedWindow>('desktop.window.create'),
  windowTitle: defineEndpoint<Target & { title: string }, boolean>('desktop.window.title'),
  windowSize: defineEndpoint<Target & { width: number; height: number }, boolean>('desktop.window.size'),
  windowClientSize: defineEndpoint<Target & { size: LogicalSize }, boolean>('desktop.window.clientSize'),
  windowPosition: defineEndpoint<Target & { position: PhysicalPoint }, boolean>('desktop.window.position'),
  windowState: defineEndpoint<Target & { state: WindowState }, boolean>('desktop.window.state'),
  windowVisible: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.visible'),
  windowDecorated: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.decorated'),
  windowResizable: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.resizable'),
  windowTopmost: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.topmost'),
  windowEnabled: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.enabled'),
  windowFocusable: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.focusable'),
  windowConstraints: defineEndpoint<Target & { constraints: WindowSizeConstraints }, boolean>('desktop.window.constraints'),
  windowEffect: defineEndpoint<Target & { effect: WindowEffect }, boolean>('desktop.window.effect'),
  windowCenter: defineEndpoint<Target, boolean>('desktop.window.center'),
  windowFocus: defineEndpoint<Target, boolean>('desktop.window.focus'),
  windowClose: defineEndpoint<Target, boolean>('desktop.window.close'),
  windowInteractionCapabilities: defineEndpoint<Target, number>('desktop.window.interactionCapabilities'),
  windowCursor: defineEndpoint<Target & { icon: CursorIcon }, boolean>('desktop.window.cursor'),
  windowCursorVisible: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.cursorVisible'),
  windowCursorPosition: defineEndpoint<Target & { position: PhysicalPoint }, boolean>('desktop.window.cursorPosition'),
  windowCursorConfinement: defineStreamEndpoint<Target, CursorConfinementState>('desktop.window.cursorConfinement'),
  windowCursorGrab: defineEndpoint<Target & { mode: CursorGrabMode }, boolean>('desktop.window.cursorGrab'),
  windowHitTest: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.hitTest'),
  windowMoveDrag: defineEndpoint<Target, boolean>('desktop.window.moveDrag'),
  windowResizeDrag: defineEndpoint<Target & { edge: ResizeEdge }, boolean>('desktop.window.resizeDrag'),
  windowAttention: defineEndpoint<Target & { kind: UserAttentionKind; requested: boolean }, boolean>('desktop.window.attention'),
  windowProgress: defineEndpoint<Target & { progress: TaskbarProgress }, boolean>('desktop.window.progress'),
  windowBadge: defineEndpoint<Target & { text: string | null }, boolean>('desktop.window.badge'),
  windowWorkspaces: defineEndpoint<Target & { value: boolean }, boolean>('desktop.window.workspaces'),
  windowTitleBar: defineEndpoint<Target & { style: WindowTitleBarStyle }, boolean>('desktop.window.titleBar'),
  windowOwner: defineEndpoint<Target & { ownerWindowId: string | null }, boolean>('desktop.window.owner'),
  windowEvents: defineStreamEndpoint<Target, WindowEvent>('desktop.window.events'),
  webviewInfo: defineEndpoint<WebViewTarget, WebViewInfo>('desktop.webview.info'),
  webviewNavigate: defineEndpoint<WebViewTarget & { url: string }, boolean>('desktop.webview.navigate'),
  webviewReload: defineEndpoint<WebViewTarget, boolean>('desktop.webview.reload'),
  webviewStop: defineEndpoint<WebViewTarget, boolean>('desktop.webview.stop'),
  webviewBack: defineEndpoint<WebViewTarget, boolean>('desktop.webview.back'),
  webviewForward: defineEndpoint<WebViewTarget, boolean>('desktop.webview.forward'),
  webviewZoom: defineEndpoint<WebViewTarget & { factor: number }, boolean>('desktop.webview.zoom'),
  webviewDevtools: defineEndpoint<WebViewTarget & { value: boolean }, boolean>('desktop.webview.devtools'),
  webviewBrowsingData: defineEndpoint<WebViewTarget, number>('desktop.webview.browsingData'),
  webviewClearBrowsingData: defineEndpoint<WebViewTarget & { kinds: number }, boolean>('desktop.webview.clearBrowsingData'),
  webviewPresentationCapabilities: defineEndpoint<WebViewTarget, WebViewPresentationInfo>('desktop.webview.presentationCapabilities'),
  webviewUserAgent: defineEndpoint<WebViewTarget & { userAgent: string | null }, boolean>('desktop.webview.userAgent'),
  webviewBackground: defineEndpoint<WebViewTarget & { color: RgbaColor }, boolean>('desktop.webview.background'),
  webviewPrint: defineEndpoint<WebViewTarget & { dialog: WebViewPrintDialog }, boolean>('desktop.webview.print'),
  webviewList: defineEndpoint<Target, WebViewIdentity[]>('desktop.webview.list'),
  webviewCreate: defineEndpoint<WebViewCreateOptions, WebViewIdentity>('desktop.webview.create'),
  webviewBounds: defineEndpoint<WebViewTarget & { bounds: LogicalRect }, boolean>('desktop.webview.bounds'),
  webviewVisible: defineEndpoint<WebViewTarget & { value: boolean }, boolean>('desktop.webview.visible'),
  webviewReparent: defineEndpoint<WebViewTarget & { destinationWindowId: string; bounds: LogicalRect }, boolean>('desktop.webview.reparent'),
  webviewClose: defineEndpoint<WebViewTarget, boolean>('desktop.webview.close'),
  imageCreate: defineEndpoint<{ width: number; height: number; rgba: string }, ImageDescriptor>('desktop.image.create'),
  imageDecode: defineEndpoint<{ encoded: string }, ImageDescriptor>('desktop.image.decode'),
  serviceCapabilities: defineEndpoint<Record<string, never>, ServiceCapabilities>('desktop.services.capabilities'),
  clipboardClear: defineEndpoint<Record<string, never>, boolean>('desktop.clipboard.clear'),
  clipboardReadText: defineEndpoint<Record<string, never>, string | null>('desktop.clipboard.readText'),
  clipboardReadHtml: defineEndpoint<Record<string, never>, string | null>('desktop.clipboard.readHtml'),
  clipboardReadImage: defineEndpoint<Record<string, never>, ImageDescriptor | null>('desktop.clipboard.readImage'),
  clipboardWriteText: defineEndpoint<{ text: string }, boolean>('desktop.clipboard.writeText'),
  clipboardWriteHtml: defineEndpoint<{ text: string }, boolean>('desktop.clipboard.writeHtml'),
  clipboardWriteImage: defineEndpoint<Token, boolean>('desktop.clipboard.writeImage'),
  notificationsSend: defineEndpoint<NotificationOptions, { id: string }>('desktop.notifications.send'),
  shortcutsRegister: defineEndpoint<MenuShortcut & Target, Token>('desktop.shortcuts.register'),
  shortcutsEvents: defineStreamEndpoint<Token, { state: 'Pressed' | 'Released' }>('desktop.shortcuts.events'),
  imageInfo: defineEndpoint<Token, ImageDescriptor>('desktop.image.info'),
  imagePixels: defineBinaryEndpoint<Token>('desktop.image.pixels'),
  resourceClose: defineEndpoint<Token, boolean>('desktop.resource.close'),
  pathDirectory: defineEndpoint<{ directory: DirectoryKind }, { path: string }>('desktop.path.directory'),
  pathKnownDirectory: defineEndpoint<{ directory: KnownDirectoryKind }, { path: string }>('desktop.path.knownDirectory'),
  pathSeparators: defineEndpoint<Record<string, never>, { directory: string; list: string }>('desktop.path.separators'),
  pathJoin: defineEndpoint<{ paths: readonly string[] }, string>('desktop.path.join'),
  pathResolve: defineEndpoint<{ paths: readonly string[] }, string>('desktop.path.resolve'),
  pathNormalize: defineEndpoint<{ path: string }, string>('desktop.path.normalize'),
  pathRelative: defineEndpoint<{ from: string; to: string }, string>('desktop.path.relative'),
  pathDirname: defineEndpoint<{ path: string }, string>('desktop.path.dirname'),
  pathBasename: defineEndpoint<{ path: string; suffix?: string }, string>('desktop.path.basename'),
  pathExtname: defineEndpoint<{ path: string }, string>('desktop.path.extname'),
  pathIsAbsolute: defineEndpoint<{ path: string }, boolean>('desktop.path.isAbsolute'),
  dialogMessage: defineEndpoint<Target & { options: MessageDialogOptions }, MessageDialogResult>('desktop.dialog.message'),
  dialogFile: defineEndpoint<Target & { options: FileDialogOptions }, FileDialogResult>('desktop.dialog.file'),
  eventsEmit: defineEndpoint<{ name: string; payload: JsonValue; target?: EventTarget }, EventDispatchResult>('desktop.events.emit'),
  eventsListen: defineStreamEndpoint<{ name: string; scope: EventScope; once: boolean }, EventStreamFrame>('desktop.events.listen'),
  menuCreate: defineEndpoint<{ items: readonly MenuItem[] }, Token>('desktop.menu.create'),
  menuSetItems: defineEndpoint<Token & { items: readonly MenuItem[]; parentId?: string }, boolean>('desktop.menu.setItems'),
  menuInsert: defineEndpoint<Token & { index: number; items: readonly MenuItem[]; parentId?: string }, boolean>('desktop.menu.insert'),
  menuRemove: defineEndpoint<Token & { itemId: string }, boolean>('desktop.menu.remove'),
  menuReorder: defineEndpoint<Token & { itemIds: readonly string[]; parentId?: string }, boolean>('desktop.menu.reorder'),
  menuAttach: defineEndpoint<Target & Token, boolean>('desktop.menu.attach'),
  menuDetach: defineEndpoint<Token, boolean>('desktop.menu.detach'),
  menuAttachApplication: defineEndpoint<Token, boolean>('desktop.menu.attachApplication'),
  menuUpdate: defineEndpoint<Token & MenuItemState & { itemId: string }, boolean>('desktop.menu.update'),
  menuEvents: defineStreamEndpoint<Token, { itemId: string }>('desktop.menu.events'),
  menuCapabilities: defineEndpoint<Token, MenuCapabilities>('desktop.menu.capabilities'),
  menuPopup: defineEndpoint<Token & Target & { position?: PhysicalPoint }, boolean>('desktop.menu.popup'),
  trayCreate: defineEndpoint<{ tooltip: string; imageToken?: string; menu?: readonly MenuItem[]; menuPolicy?: TrayMenuPolicy }, Token>('desktop.tray.create'),
  trayUpdate: defineEndpoint<Token & { tooltip: string }, boolean>('desktop.tray.update'),
  trayVisible: defineEndpoint<Token & { visible: boolean }, boolean>('desktop.tray.visible'),
  trayImage: defineEndpoint<Token & { imageToken: string }, boolean>('desktop.tray.image'),
  trayRectangle: defineEndpoint<Token, TrayRectangle | null>('desktop.tray.rectangle'),
  trayEvents: defineStreamEndpoint<Token, { activation: 'LeftClick' | 'RightClick' | 'DoubleClick' }>('desktop.tray.events'),
  trayInteractionCapabilities: defineEndpoint<Token, TrayInteractionCapabilities>('desktop.tray.interactionCapabilities'),
  trayMenuPolicy: defineEndpoint<Token & { policy: TrayMenuPolicy }, boolean>('desktop.tray.menuPolicy'),
  trayMenuAttached: defineEndpoint<Token & { attached: boolean }, boolean>('desktop.tray.menuAttached'),
  trayMenuUpdate: defineEndpoint<Token & MenuItemState & { itemId: string }, boolean>('desktop.tray.menuUpdate'),
  traySetMenu: defineEndpoint<Token & { items: readonly MenuItem[] | null }, boolean>('desktop.tray.setMenu'),
  trayPointerEvents: defineStreamEndpoint<Token, TrayPointerEvent>('desktop.tray.pointerEvents'),
  trayMenuEvents: defineStreamEndpoint<Token, { itemId: string }>('desktop.tray.menuEvents'),
});

const target = (windowId?: string): Target => windowId === undefined ? {} : { windowId };
const webTarget = (selection?: string | WebViewTarget): WebViewTarget => typeof selection === 'string' ? { windowId: selection } : selection ?? {};

/** One document-owned subscription. Await ready before emitting an event that this listener must receive. */
export class EventSubscription<T = JsonValue> implements AsyncIterableIterator<GuestEvent<T>> {
  readonly ready: Promise<void>;
  private closed = false;

  constructor(private readonly stream: AsyncIterableIterator<EventStreamFrame>, private readonly name: string,
    private readonly scope: EventScope) {
    this.ready = this.initialize();
    // The subscription may be cancelled without callers observing its readiness promise.
    void this.ready.catch(() => {});
  }

  private async initialize(): Promise<void> {
    const first = await this.stream.next();
    if (first.done) throw new DesktopError(this.closed ? 'cancelled' : 'protocol_error', 'The event subscription closed before registration.');
    if (first.value?.kind !== 'Ready' || first.value.event != null) {
      await this.stream.return?.();
      throw new DesktopError('protocol_error', 'The event subscription did not start with a readiness frame.');
    }
  }

  [Symbol.asyncIterator](): AsyncIterableIterator<GuestEvent<T>> { return this; }

  async next(): Promise<IteratorResult<GuestEvent<T>>> {
    if (this.closed) return { done: true, value: undefined };
    try { await this.ready; }
    catch (error) { if (this.closed) return { done: true, value: undefined }; throw error; }
    if (this.closed) return { done: true, value: undefined };
    const item = await this.stream.next();
    if (item.done) { this.closed = true; return { done: true, value: undefined }; }
    const event = item.value?.event;
    const route = event?.target;
    const validRoute = route && route.kind === this.scope && (
      route.kind === 'App' || route.kind === 'Window' && typeof route.windowId === 'string' && route.windowId.length > 0
      || route.kind === 'WebView' && typeof route.webViewId === 'string' && route.webViewId.length > 0);
    if (item.value?.kind !== 'Event' || !event || typeof event !== 'object'
        || event.name !== this.name || !Object.hasOwn(event, 'payload') || !validRoute) {
      await this.return();
      throw new DesktopError('protocol_error', 'The event subscription received an invalid event frame.');
    }
    return { done: false, value: event as GuestEvent<T> };
  }

  async return(): Promise<IteratorResult<GuestEvent<T>>> {
    this.closed = true;
    await this.stream.return?.();
    return { done: true, value: undefined };
  }

  async throw(error?: unknown): Promise<IteratorResult<GuestEvent<T>>> { await this.return(); throw error; }
  async unsubscribe(): Promise<void> { await this.return(); }
}

function listenEvent<T>(client: DesktopClient, name: string, options: EventListenOptions = {}): EventSubscription<T> {
  const scope = options.scope ?? 'Window';
  return new EventSubscription<T>(client.stream(desktopEndpoints.eventsListen, { name, scope, once: options.once ?? false }, options), name, scope);
}

async function onceEvent<T>(client: DesktopClient, name: string, options: Omit<EventListenOptions, 'once'> = {}): Promise<GuestEvent<T>> {
  const subscription = listenEvent<T>(client, name, { ...options, once: true });
  try {
    await subscription.ready;
    const item = await subscription.next();
    if (item.done) throw new DesktopError('event_closed', 'The subscription ended before receiving an event.');
    return item.value;
  }
  finally { await subscription.unsubscribe(); }
}

/** A token is valid only in the document that created it, including when its value is copied. */
export class DesktopResource {
  private closed = false;
  private closing: Promise<void> | undefined;
  private readonly streams = new Set<AsyncIterableIterator<unknown>>();
  constructor(protected readonly client: DesktopClient, readonly token: string) {}
  protected check(): void { if (this.closed) throw new DesktopError('disposed', 'The desktop resource was closed.'); }
  close(options?: InvokeOptions): Promise<void> {
    if (this.closed) return Promise.resolve();
    return this.closing ??= this.closeCore(options).finally(() => { this.closing = undefined; });
  }
  private async closeCore(options?: InvokeOptions): Promise<void> {
    await this.client.invoke(desktopEndpoints.resourceClose, { token: this.token }, options);
    this.closed = true;
    await Promise.all([...this.streams].map(stream => stream.return?.()));
    this.streams.clear();
  }
  protected track<T>(stream: AsyncIterableIterator<T>): AsyncIterableIterator<T> {
    this.streams.add(stream);
    const release = () => this.streams.delete(stream);
    return {
      [Symbol.asyncIterator]() { return this; },
      async next() {
        try { const item = await stream.next(); if (item.done) release(); return item; }
        catch (error) { release(); throw error; }
      },
      async return() {
        try { return await stream.return?.() ?? { done: true, value: undefined }; }
        finally { release(); }
      },
      async throw(error?: unknown) {
        try { if (stream.throw) return await stream.throw(error); throw error; }
        finally { release(); }
      },
    };
  }
}

export class DesktopImage extends DesktopResource {
  constructor(client: DesktopClient, descriptor: ImageDescriptor) {
    super(client, descriptor.token); this.width = descriptor.width; this.height = descriptor.height;
  }
  readonly width: number;
  readonly height: number;
  pixels(options?: StreamOptions): AsyncIterableIterator<Uint8Array> {
    this.check(); return this.track(this.client.binary(desktopEndpoints.imagePixels, { token: this.token }, options));
  }
}

export class DesktopMenu extends DesktopResource {
  /** Replaces the root or one owned submenu in a single native transaction. */
  setItems(items: readonly MenuItem[], parentId?: string, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuSetItems, { token: this.token, items, ...(parentId === undefined ? {} : { parentId }) }, options);
  }
  insert(index: number, items: readonly MenuItem[], parentId?: string, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuInsert, { token: this.token, index, items, ...(parentId === undefined ? {} : { parentId }) }, options);
  }
  remove(itemId: string, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuRemove, { token: this.token, itemId }, options);
  }
  /** Each direct child ID must occur exactly once. */
  reorder(itemIds: readonly string[], parentId?: string, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuReorder, { token: this.token, itemIds, ...(parentId === undefined ? {} : { parentId }) }, options);
  }
  capabilities(options?: InvokeOptions): Promise<MenuCapabilities> {
    this.check(); return this.client.invoke(desktopEndpoints.menuCapabilities, { token: this.token }, options);
  }
  popup(windowId?: string, position?: PhysicalPoint, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuPopup, { token: this.token, ...target(windowId), ...(position ? { position } : {}) }, options);
  }
  attach(windowId?: string, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuAttach, { token: this.token, ...target(windowId) }, options);
  }
  /** Requires a host-configured source window and its separate endpoint grant. */
  attachApplication(options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuAttachApplication, { token: this.token }, options);
  }
  detach(options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuDetach, { token: this.token }, options);
  }
  update(itemId: string, state: MenuItemState, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.menuUpdate, { token: this.token, itemId, ...state }, options);
  }
  events(options?: StreamOptions): AsyncIterableIterator<{ itemId: string }> {
    this.check(); return this.track(this.client.stream(desktopEndpoints.menuEvents, { token: this.token }, options));
  }
}

export class DesktopShortcut extends DesktopResource {
  /** Release events are emitted only when the platform advertises globalHotkeyRelease. */
  events(options?: StreamOptions): AsyncIterableIterator<{ state: 'Pressed' | 'Released' }> {
    this.check(); return this.track(this.client.stream(desktopEndpoints.shortcutsEvents, { token: this.token }, options));
  }
}

export class DesktopTray extends DesktopResource {
  /** Replaces the owned menu graph, or removes it with null. A pinned native popup can temporarily reject another replacement. */
  setMenu(items: readonly MenuItem[] | null, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.traySetMenu, { token: this.token, items }, options);
  }
  interactionCapabilities(options?: InvokeOptions): Promise<TrayInteractionCapabilities> {
    this.check(); return this.client.invoke(desktopEndpoints.trayInteractionCapabilities, { token: this.token }, options);
  }
  setMenuPolicy(policy: TrayMenuPolicy, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.trayMenuPolicy, { token: this.token, policy }, options);
  }
  setMenuAttached(attached: boolean, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.trayMenuAttached, { token: this.token, attached }, options);
  }
  updateMenuItem(itemId: string, state: MenuItemState, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.trayMenuUpdate, { token: this.token, itemId, ...state }, options);
  }
  pointerEvents(options?: StreamOptions): AsyncIterableIterator<TrayPointerEvent> {
    this.check(); return this.track(this.client.stream(desktopEndpoints.trayPointerEvents, { token: this.token }, options));
  }
  menuEvents(options?: StreamOptions): AsyncIterableIterator<{ itemId: string }> {
    this.check(); return this.track(this.client.stream(desktopEndpoints.trayMenuEvents, { token: this.token }, options));
  }
  update(tooltip: string, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.trayUpdate, { token: this.token, tooltip }, options);
  }
  setVisible(visible: boolean, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.trayVisible, { token: this.token, visible }, options);
  }
  setImage(image: DesktopImage, options?: InvokeOptions): Promise<boolean> {
    this.check(); return this.client.invoke(desktopEndpoints.trayImage, { token: this.token, imageToken: image.token }, options);
  }
  rectangle(options?: InvokeOptions): Promise<TrayRectangle | null> {
    this.check(); return this.client.invoke(desktopEndpoints.trayRectangle, { token: this.token }, options);
  }
  events(options?: StreamOptions): AsyncIterableIterator<{ activation: 'LeftClick' | 'RightClick' | 'DoubleClick' }> {
    this.check(); return this.track(this.client.stream(desktopEndpoints.trayEvents, { token: this.token }, options));
  }
}

/** Native authority authenticates the caller; optional window IDs require backend allowlist grants. */
const selectedFiles = new WeakMap<DesktopClient, WeakMap<SelectedFile, string>>();

export function createDesktopApi(client: DesktopClient) {
  const selections = selectedFiles.get(client) ?? new WeakMap<SelectedFile, string>();
  selectedFiles.set(client, selections);
  function createTray(config: TrayCreateOptions, options?: InvokeOptions): Promise<DesktopTray>;
  function createTray(tooltip: string, image?: DesktopImage, options?: InvokeOptions): Promise<DesktopTray>;
  async function createTray(value: string | TrayCreateOptions, imageOrOptions?: DesktopImage | InvokeOptions, options?: InvokeOptions): Promise<DesktopTray> {
    const config = typeof value === 'string' ? { tooltip: value, image: imageOrOptions instanceof DesktopImage ? imageOrOptions : undefined } : value;
    const invokeOptions = typeof value === 'string' ? options : imageOrOptions as InvokeOptions | undefined;
    return new DesktopTray(client, (await client.invoke(desktopEndpoints.trayCreate,
      { tooltip: config.tooltip, ...(config.image ? { imageToken: config.image.token } : {}),
        ...('menu' in config ? { menu: config.menu } : {}), ...('menuPolicy' in config ? { menuPolicy: config.menuPolicy } : {}) }, invokeOptions)).token);
  }
  return {
    getFilePath: (file: File | SelectedFile, options?: InvokeOptions): Promise<string> => {
      if (file && 'kind' in file && file.kind === 'native-file') {
        const path = selections.get(file);
        if (options?.signal?.aborted) return Promise.reject(new DesktopError('cancelled', 'The request was cancelled.'));
        return path === undefined ? Promise.reject(new DesktopError('file_path_unavailable', 'Unknown native file selection.')) : Promise.resolve(path);
      }
      return client.getFilePath(file as File, options);
    },
    app: {
      info: (options?: InvokeOptions) => client.invoke(desktopEndpoints.appInfo, {}, options),
      windows: (options?: InvokeOptions) => client.invoke(desktopEndpoints.appWindows, {}, options),
      exit: (options?: InvokeOptions) => client.invoke(desktopEndpoints.appExit, {}, options),
      capabilities: (options?: InvokeOptions) => client.invoke(desktopEndpoints.appCapabilities, {}, options),
      monitors: (options?: InvokeOptions) => client.invoke(desktopEndpoints.appMonitors, {}, options),
      currentMonitor: (windowId?: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.appCurrentMonitor, target(windowId), options),
      monitorFromPoint: (point: PhysicalPoint, options?: InvokeOptions) => client.invoke(desktopEndpoints.appMonitorFromPoint, { point }, options),
      show: (options?: InvokeOptions) => client.invoke(desktopEndpoints.appShow, {}, options),
      hide: (options?: InvokeOptions) => client.invoke(desktopEndpoints.appHide, {}, options),
      restart: (options?: InvokeOptions) => client.invoke(desktopEndpoints.appRestart, {}, options),
    },
    /** Creates an application-owned window. Creator navigation does not close it or grant additional target access. */
    createWindow: (request: WindowCreateOptions, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowCreate, request, options),
    /** Lists views in the authenticated or explicitly allowed parent window. */
    webviews: (windowId?: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewList, target(windowId), options),
    /** Creates a parent-owned child. Closing its parent closes the child; creator navigation leaves it open. */
    createWebView: (request: WebViewCreateOptions, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewCreate, request, options),
    window: (windowId?: string) => ({
      info: (options?: InvokeOptions) => client.invoke(desktopEndpoints.windowInfo, target(windowId), options),
      setTitle: (title: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowTitle, { ...target(windowId), title }, options),
      setSize: (width: number, height: number, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowSize, { ...target(windowId), width, height }, options),
      setClientSize: (size: LogicalSize, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowClientSize, { ...target(windowId), size }, options),
      setPosition: (position: PhysicalPoint, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowPosition, { ...target(windowId), position }, options),
      setState: (state: WindowState, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowState, { ...target(windowId), state }, options),
      setVisible: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowVisible, { ...target(windowId), value }, options),
      setDecorated: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowDecorated, { ...target(windowId), value }, options),
      setResizable: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowResizable, { ...target(windowId), value }, options),
      setAlwaysOnTop: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowTopmost, { ...target(windowId), value }, options),
      setEnabled: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowEnabled, { ...target(windowId), value }, options),
      /** Controls future focus acquisition independently of enabled state; it does not force blur. */
      setFocusable: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowFocusable, { ...target(windowId), value }, options),
      setConstraints: (constraints: WindowSizeConstraints, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowConstraints, { ...target(windowId), constraints }, options),
      setEffect: (effect: WindowEffect, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowEffect, { ...target(windowId), effect }, options),
      center: (options?: InvokeOptions) => client.invoke(desktopEndpoints.windowCenter, target(windowId), options),
      focus: (options?: InvokeOptions) => client.invoke(desktopEndpoints.windowFocus, target(windowId), options),
      close: (options?: InvokeOptions) => client.invoke(desktopEndpoints.windowClose, target(windowId), options),
      interactionCapabilities: (options?: InvokeOptions) => client.invoke(desktopEndpoints.windowInteractionCapabilities, target(windowId), options),
      setCursor: (icon: CursorIcon, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowCursor, { ...target(windowId), icon }, options),
      setCursorVisible: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowCursorVisible, { ...target(windowId), value }, options),
      setCursorPosition: (position: PhysicalPoint, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowCursorPosition, { ...target(windowId), position }, options),
      requestCursorConfinement: (options?: StreamOptions) => client.stream(desktopEndpoints.windowCursorConfinement, target(windowId), options),
      setCursorGrab: (mode: CursorGrabMode, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowCursorGrab, { ...target(windowId), mode }, options),
      setHitTestVisible: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowHitTest, { ...target(windowId), value }, options),
      beginMoveDrag: (options?: InvokeOptions) => client.invoke(desktopEndpoints.windowMoveDrag, target(windowId), options),
      beginResizeDrag: (edge: ResizeEdge, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowResizeDrag, { ...target(windowId), edge }, options),
      setAttention: (kind: UserAttentionKind, requested: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowAttention, { ...target(windowId), kind, requested }, options),
      setTaskbarProgress: (progress: TaskbarProgress, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowProgress, { ...target(windowId), progress }, options),
      setBadge: (text: string | null, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowBadge, { ...target(windowId), text }, options),
      setVisibleOnAllWorkspaces: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowWorkspaces, { ...target(windowId), value }, options),
      setTitleBarStyle: (style: WindowTitleBarStyle, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowTitleBar, { ...target(windowId), style }, options),
      setOwner: (ownerWindowId: string | null, options?: InvokeOptions) => client.invoke(desktopEndpoints.windowOwner, { ...target(windowId), ownerWindowId }, options),
      events: (options?: StreamOptions) => client.stream(desktopEndpoints.windowEvents, target(windowId), options),
    }),
    webview: (selection?: string | WebViewTarget) => ({
      setBounds: (bounds: LogicalRect, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewBounds, { ...webTarget(selection), bounds }, options),
      setVisible: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewVisible, { ...webTarget(selection), value }, options),
      reparent: (destinationWindowId: string, bounds: LogicalRect, options?: InvokeOptions) =>
        client.invoke(desktopEndpoints.webviewReparent, { ...webTarget(selection), destinationWindowId, bounds }, options),
      close: (options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewClose, webTarget(selection), options),
      info: (options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewInfo, webTarget(selection), options),
      navigate: (url: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewNavigate, { ...webTarget(selection), url }, options),
      reload: (options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewReload, webTarget(selection), options),
      stop: (options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewStop, webTarget(selection), options),
      back: (options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewBack, webTarget(selection), options),
      forward: (options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewForward, webTarget(selection), options),
      setZoom: (factor: number, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewZoom, { ...webTarget(selection), factor }, options),
      setDevTools: (value: boolean, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewDevtools, { ...webTarget(selection), value }, options),
      browsingData: (options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewBrowsingData, webTarget(selection), options),
      /** Deletes data in this browser context, including any explicitly shared-context views. */
      clearBrowsingData: (kinds: number, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewClearBrowsingData, { ...webTarget(selection), kinds }, options),
      presentationCapabilities: (options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewPresentationCapabilities, webTarget(selection), options),
      setUserAgent: (userAgent: string | null, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewUserAgent, { ...webTarget(selection), userAgent }, options),
      setBackgroundColor: (color: RgbaColor, options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewBackground, { ...webTarget(selection), color }, options),
      /** Submits a native print-dialog request; completion does not assert that printing occurred. */
      print: (dialog: WebViewPrintDialog = 'System', options?: InvokeOptions) => client.invoke(desktopEndpoints.webviewPrint, { ...webTarget(selection), dialog }, options),
    }),
    events: {
      listen: <T = JsonValue>(name: string, options?: EventListenOptions) => listenEvent<T>(client, name, options),
      once: <T = JsonValue>(name: string, options?: Omit<EventListenOptions, 'once'>) => onceEvent<T>(client, name, options),
      /** App targets fan out only to explicitly authorized subscriptions; delivered is the actual recipient count. */
      emit: (name: string, payload: JsonValue, destination: EventTarget = { kind: 'Window' }, options?: InvokeOptions) =>
        client.invoke(desktopEndpoints.eventsEmit, { name, payload, target: destination }, options),
    },
    directory: async (directory: DirectoryKind, options?: InvokeOptions) =>
      (await client.invoke(desktopEndpoints.pathDirectory, { directory }, options)).path,
    knownDirectory: async (directory: KnownDirectoryKind, options?: InvokeOptions) =>
      (await client.invoke(desktopEndpoints.pathKnownDirectory, { directory }, options)).path,
    /** Pure host-OS path syntax. These operations never grant filesystem access. */
    path: {
      separators: (options?: InvokeOptions) => client.invoke(desktopEndpoints.pathSeparators, {}, options),
      join: (paths: readonly string[], options?: InvokeOptions) => client.invoke(desktopEndpoints.pathJoin, { paths }, options),
      /** Resolves against the stable base selected by the host, defaulting to the executable directory. */
      resolve: (paths: readonly string[], options?: InvokeOptions) => client.invoke(desktopEndpoints.pathResolve, { paths }, options),
      normalize: (path: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.pathNormalize, { path }, options),
      relative: (from: string, to: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.pathRelative, { from, to }, options),
      dirname: (path: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.pathDirname, { path }, options),
      basename: (path: string, suffix?: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.pathBasename, { path, ...(suffix === undefined ? {} : { suffix }) }, options),
      /** The extension includes its leading dot, following .NET Path.GetExtension. */
      extname: (path: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.pathExtname, { path }, options),
      isAbsolute: (path: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.pathIsAbsolute, { path }, options),
    },
    capabilities: (options?: InvokeOptions) => client.invoke(desktopEndpoints.serviceCapabilities, {}, options),
    clipboard: {
      clear: (options?: InvokeOptions) => client.invoke(desktopEndpoints.clipboardClear, {}, options),
      readText: (options?: InvokeOptions) => client.invoke(desktopEndpoints.clipboardReadText, {}, options),
      readHtml: (options?: InvokeOptions) => client.invoke(desktopEndpoints.clipboardReadHtml, {}, options),
      readImage: async (options?: InvokeOptions) => {
        const descriptor = await client.invoke(desktopEndpoints.clipboardReadImage, {}, options);
        return descriptor === null ? null : new DesktopImage(client, descriptor);
      },
      writeText: (text: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.clipboardWriteText, { text }, options),
      writeHtml: (text: string, options?: InvokeOptions) => client.invoke(desktopEndpoints.clipboardWriteHtml, { text }, options),
      writeImage: (image: DesktopImage, options?: InvokeOptions) => client.invoke(desktopEndpoints.clipboardWriteImage, { token: image.token }, options),
    },
    /** A receipt confirms OS submission, not visible delivery. Application identity is configured by the host. */
    /** Receipt confirms submission. Sound/theme names are bounded tokens; Linux image icons use owned resources up to 256 by 256 pixels. */
    notify: (notification: NotificationOptions, options?: InvokeOptions) => client.invoke(desktopEndpoints.notificationsSend, notification, options),
    registerShortcut: async (shortcut: MenuShortcut, windowId?: string, options?: InvokeOptions) =>
      new DesktopShortcut(client, (await client.invoke(desktopEndpoints.shortcutsRegister, { ...shortcut, ...target(windowId) }, options)).token),
    dialog: {
      async selectFiles(dialog: FileDialogOptions & { readonly kind: 'OpenFile' | 'OpenFiles' },
        windowId?: string, options?: InvokeOptions): Promise<readonly SelectedFile[]> {
        if (dialog.kind !== 'OpenFile' && dialog.kind !== 'OpenFiles') throw new DesktopError('invalid_args', 'Select files only.');
        const result = await client.invoke(desktopEndpoints.dialogFile, { ...target(windowId), options: dialog }, options);
        if (result.outcome !== 'Accepted') return [];
        return result.paths.map(path => {
          const selection = Object.freeze({ kind: 'native-file' as const, name: path.split(/[\\/]/).pop()! });
          selections.set(selection, path);
          return selection;
        });
      },
      message: (dialog: MessageDialogOptions, windowId?: string, options?: InvokeOptions) =>
        client.invoke(desktopEndpoints.dialogMessage, { ...target(windowId), options: dialog }, options),
      file: (dialog: FileDialogOptions, windowId?: string, options?: InvokeOptions) =>
        client.invoke(desktopEndpoints.dialogFile, { ...target(windowId), options: dialog }, options),
    },
    createImage: async (width: number, height: number, rgba: Uint8Array, options?: InvokeOptions) => {
      if (rgba.length > 512 * 1024 || !Number.isInteger(width) || !Number.isInteger(height)
          || width <= 0 || height <= 0 || width * height * 4 !== rgba.length)
        throw new DesktopError('invalid_args', 'RGBA dimensions are invalid or exceed 512 KiB.');
      let binary = ''; for (const byte of rgba) binary += String.fromCharCode(byte);
      return new DesktopImage(client, await client.invoke(desktopEndpoints.imageCreate, { width, height, rgba: btoa(binary) }, options));
    },
    decodeImage: async (encoded: Uint8Array, options?: InvokeOptions) => {
      if (encoded.length > 512 * 1024) throw new DesktopError('invalid_args', 'Encoded image data exceeds 512 KiB.');
      let binary = ''; for (const byte of encoded) binary += String.fromCharCode(byte);
      return new DesktopImage(client, await client.invoke(desktopEndpoints.imageDecode, { encoded: btoa(binary) }, options));
    },
    createMenu: async (items: readonly MenuItem[], options?: InvokeOptions) =>
      new DesktopMenu(client, (await client.invoke(desktopEndpoints.menuCreate, { items }, options)).token),
    createTray,
  };
}

export function toPhysical(value: number, scale: number): number {
  if (!Number.isFinite(value) || !Number.isFinite(scale) || scale <= 0)
    throw new DesktopError('invalid_args', 'DPI coordinates require finite values and a positive scale.');
  const scaled = value * scale;
  const result = Math.sign(scaled) * Math.round(Math.abs(scaled));
  if (!Number.isSafeInteger(result) || result < -2147483648 || result > 2147483647)
    throw new DesktopError('invalid_args', 'The physical coordinate exceeds a 32-bit integer.');
  return result;
}

export function toLogical(value: number, scale: number): number {
  if (!Number.isFinite(value) || !Number.isFinite(scale) || scale <= 0)
    throw new DesktopError('invalid_args', 'DPI coordinates require finite values and a positive scale.');
  return value / scale;
}
