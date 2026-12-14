import { DesktopStream } from './streams.js';
import { DesktopUpload, type UploadSource } from './uploads.js';
export type { UploadSource } from './uploads.js';

/** A generated endpoint binds its JSON request and response types to its ID. */
export interface Endpoint<TArgs, TResult> {
  readonly id: string;
  readonly kind?: 'invoke';
  readonly requestType?: (args: TArgs) => TArgs;
  readonly responseType?: () => TResult;
}

export interface StreamEndpoint<TArgs, TItem> {
  readonly id: string;
  readonly kind: 'stream';
  readonly requestType?: (args: TArgs) => TArgs;
  readonly responseType?: () => TItem;
}

export interface BinaryEndpoint<TArgs> {
  readonly id: string;
  readonly kind: 'binary';
  readonly requestType?: (args: TArgs) => TArgs;
}

export interface UploadStreamEndpoint<TArgs, TItem> {
  readonly id: string;
  readonly kind: 'uploadStream';
  readonly requestType?: (args: TArgs) => TArgs;
  readonly responseType?: () => TItem;
}

export interface UploadBinaryEndpoint<TArgs> {
  readonly id: string;
  readonly kind: 'uploadBinary';
  readonly requestType?: (args: TArgs) => TArgs;
}

export function defineUploadStreamEndpoint<TArgs, TItem>(id: string): UploadStreamEndpoint<TArgs, TItem> {
  defineEndpoint(id);
  return Object.freeze({ id, kind: 'uploadStream' });
}

export function defineUploadBinaryEndpoint<TArgs>(id: string): UploadBinaryEndpoint<TArgs> {
  defineEndpoint(id);
  return Object.freeze({ id, kind: 'uploadBinary' });
}

export interface UploadEndpoint<TArgs, TResult> {
  readonly id: string;
  readonly kind: 'upload';
  readonly requestType?: (args: TArgs) => TArgs;
  readonly responseType?: () => TResult;
}

export function defineUploadEndpoint<TArgs, TResult>(id: string): UploadEndpoint<TArgs, TResult> {
  defineEndpoint(id);
  return Object.freeze({ id, kind: 'upload' });
}

export function defineStreamEndpoint<TArgs, TItem>(id: string): StreamEndpoint<TArgs, TItem> {
  defineEndpoint(id);
  return Object.freeze({ id, kind: 'stream' });
}

export function defineBinaryEndpoint<TArgs>(id: string): BinaryEndpoint<TArgs> {
  defineEndpoint(id);
  return Object.freeze({ id, kind: 'binary' });
}

/** Used by generated contracts; defining an endpoint does not grant permission. */
export function defineEndpoint<TArgs, TResult>(id: string): Endpoint<TArgs, TResult> {
  if (typeof id !== 'string' || !id || id.length > 256) throw new DesktopError('invalid_endpoint', 'An endpoint ID is required.');
  return Object.freeze({ id });
}

/** Installed by the native host for one committed main-frame document. */
export interface DesktopBridge {
  readonly protocol: { readonly major: number; readonly minor: number };
  readonly epoch: string;
  readonly active?: boolean;
  readonly assetBase: string;
  readonly supportsFileObjects?: boolean;
  /** UTF-8 envelope budget before the native bridge attaches its capability. */
  readonly envelopeLimit?: (endpoint: string) => number;
  postMessage(message: string, file?: File): void;
  subscribe(listener: (message: unknown) => void): () => void;
}

export interface DesktopClientOptions {
  /** Local admission bound, from 1 to the host maximum of 256 requests. */
  readonly maxInFlight?: number;
}

export interface InvokeOptions {
  /** Cancellation requests await the host's terminal result; mutations are not rolled back. */
  readonly signal?: AbortSignal;
}

export interface StreamOptions extends InvokeOptions {
  /** Maximum outstanding items, from 1 to 32. Default 8. */
  readonly bufferSize?: number;
}

export interface ConnectOptions extends DesktopClientOptions {
  /** Maximum wait for asynchronous native document activation; default 10 seconds. */
  readonly timeoutMs?: number;
  readonly signal?: AbortSignal;
}

export class DesktopError extends Error {
  constructor(readonly code: string, message: string) {
    super(message);
    this.name = 'DesktopError';
  }
}

interface Pending {
  resolve(value: unknown): void;
  reject(error: DesktopError): void;
  removeAbort(): void;
}

let nextClientId = 0n;

function clientPrefix(): string {
  if (globalThis.crypto?.randomUUID) return globalThis.crypto.randomUUID();
  if (globalThis.crypto?.getRandomValues) {
    const bytes = globalThis.crypto.getRandomValues(new Uint8Array(16));
    return Array.from(bytes, value => value.toString(16).padStart(2, '0')).join('');
  }
  // Nonbrowser test/custom transports may lack crypto; IDs never grant authority.
  return `client-${++nextClientId}-${Math.random().toString(36).slice(2)}`;
}

function record(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function jsonValue(value: unknown, ancestors = new Set<object>(), depth = 0): void {
  if (depth > 64) throw new DesktopError('invalid_args', 'JSON nesting exceeds 64 levels.');
  if (value === null || typeof value === 'string' || typeof value === 'boolean') return;
  if (typeof value === 'number' && Number.isFinite(value) && (!Number.isInteger(value) || Number.isSafeInteger(value))) return;
  if (typeof value !== 'object' || value === null || (!Array.isArray(value) &&
      Object.getPrototypeOf(value) !== Object.prototype && Object.getPrototypeOf(value) !== null)) {
    throw new DesktopError('invalid_args', 'Arguments must be JSON values; encode 64-bit integers as decimal strings.');
  }
  if (ancestors.has(value)) throw new DesktopError('invalid_args', 'Arguments contain a cycle.');
  ancestors.add(value);
  for (const item of Array.isArray(value) ? value : Object.values(value)) jsonValue(item, ancestors, depth + 1);
  ancestors.delete(value);
}

function installedBridge(): DesktopBridge | undefined {
  return (globalThis as typeof globalThis & { __NETWIV_DESKTOP__?: DesktopBridge }).__NETWIV_DESKTOP__;
}

function bridgeError(bridge: DesktopBridge): DesktopError | undefined {
  if (bridge.active === false) return new DesktopError('document_closed', 'The desktop document session was closed.');
  if (bridge.protocol?.major !== 1 || bridge.protocol.minor !== 0 || typeof bridge.epoch !== 'string' || !bridge.epoch ||
      typeof bridge.assetBase !== 'string' || typeof bridge.postMessage !== 'function' || typeof bridge.subscribe !== 'function') {
    return new DesktopError('protocol_mismatch', 'The NetWiv desktop bridge protocol is unsupported.');
  }
  return undefined;
}

function requestLimit(options: DesktopClientOptions): number {
  const limit = options.maxInFlight ?? 256;
  if (!Number.isInteger(limit) || limit < 1 || limit > 256) {
    throw new DesktopError('invalid_options', 'maxInFlight must be an integer from 1 to 256.');
  }
  return limit;
}

/** Each client belongs to the document active when it was created. */
export class DesktopClient {
  readonly assetBase: string;
  private readonly pending = new Map<string, Pending>();
  private readonly streams = new Map<string, DesktopStream<unknown>>();
  private readonly uploads = new Map<string, DesktopUpload<unknown>>();
  // Duplex requests already occupy a streams slot. Route only their inbound credits here.
  private readonly streamInputs = new Map<string, DesktopUpload<void>>();
  private readonly maxInFlight: number;
  private readonly idPrefix = clientPrefix();
  private nextId = 0n;
  private unsubscribe: (() => void) | undefined;
  private closed: DesktopError | undefined;
  private readonly epoch: string;

  constructor(private readonly bridge: DesktopBridge | undefined, options: DesktopClientOptions = {}) {
    this.maxInFlight = requestLimit(options);
    this.assetBase = bridge?.assetBase ?? '';
    this.epoch = bridge?.epoch ?? '';
    if (!bridge) this.closed = new DesktopError('unavailable', 'The NetWiv desktop bridge is unavailable.');
    else if (bridgeError(bridge)) this.closed = bridgeError(bridge);
    else {
      try {
        const unsubscribe = bridge.subscribe(message => this.receive(message));
        if (this.closed) unsubscribe();
        else this.unsubscribe = unsubscribe;
      }
      catch { this.closed = new DesktopError('transport_error', 'The desktop bridge subscription failed.'); }
    }
  }

  invoke<TArgs, TResult>(endpoint: Endpoint<TArgs, TResult>, args: TArgs, options: InvokeOptions = {}): Promise<TResult> {
    return this.invokeRequest(endpoint, args, options);
  }

  /** Resolve a real file input or HTML drop through the current WebView2 document. */
  getFilePath(file: File, options: InvokeOptions = {}): Promise<string> {
    if (this.closed) return Promise.reject(this.closed);
    if (!this.bridge?.supportsFileObjects) return Promise.reject(new DesktopError('unsupported', 'Browser file paths are unavailable.'));
    if (typeof File === 'undefined' || !(file instanceof File))
      return Promise.reject(new DesktopError('invalid_args', 'A browser File is required.'));
    return this.invokeRequest({ id: 'desktop.webview.getFilePath' }, {}, options, file);
  }

  private checkEnvelope(endpoint: string, envelope: string): void {
    const limit = this.bridge?.envelopeLimit?.(endpoint) ?? 1048576;
    if (envelope.length * 3 > limit && new TextEncoder().encode(envelope).byteLength > limit)
      throw new DesktopError('message_too_large', 'The desktop request exceeds its configured limit.');
  }

  private invokeRequest<TArgs, TResult>(endpoint: Endpoint<TArgs, TResult>, args: TArgs, options: InvokeOptions, file?: File): Promise<TResult> {
    if (this.closed) return Promise.reject(this.closed);
    if (options.signal?.aborted) return Promise.reject(new DesktopError('cancelled', 'The request was cancelled before admission.'));
    if (this.pending.size + this.streams.size + this.uploads.size >= this.maxInFlight) return Promise.reject(new DesktopError('busy', 'The desktop request limit was reached.'));
    let envelope: string;
    const id = `${this.idPrefix}:${++this.nextId}`;
    try {
      if (typeof endpoint?.id !== 'string' || !endpoint.id || endpoint.id.length > 256) {
        throw new DesktopError('invalid_endpoint', 'An endpoint ID is required.');
      }
      if (endpoint.kind !== undefined && endpoint.kind !== 'invoke') throw new DesktopError('invalid_endpoint_kind', 'Use the endpoint stream API.');
      // The native JSON parser's 64-level limit includes the envelope and args.
      jsonValue(args, new Set(), 2);
      envelope = JSON.stringify({ type: 'invoke', version: 1, id, endpoint: endpoint.id, args,
        epoch: this.epoch });
      this.checkEnvelope(endpoint.id, envelope);
    } catch (error) {
      return Promise.reject(error instanceof DesktopError ? error : new DesktopError('invalid_args', 'Arguments could not be serialized.'));
    }
    return new Promise<TResult>((resolve, reject) => {
      const signal = options.signal;
      let cancelSent = false;
      const cancel = () => {
        if (cancelSent || !this.pending.has(id)) return;
        cancelSent = true;
        try { this.bridge!.postMessage(JSON.stringify({ type: 'cancel', version: 1, id,
          epoch: this.epoch })); }
        catch { this.fail(new DesktopError('transport_error', 'The desktop bridge could not send cancellation.')); }
      };
      this.pending.set(id, { resolve: value => resolve(value as TResult), reject,
        removeAbort: () => signal?.removeEventListener('abort', cancel) });
      signal?.addEventListener('abort', cancel, { once: true });
      try {
        if (file) this.bridge!.postMessage(envelope, file);
        else this.bridge!.postMessage(envelope);
      } catch {
        if (!file) this.fail(new DesktopError('transport_error', 'The desktop bridge could not send the request.'));
        else {
          this.pending.delete(id);
          signal?.removeEventListener('abort', cancel);
          reject(new DesktopError('file_path_unavailable', 'The browser file could not be attached.'));
        }
      }
      if (signal?.aborted) cancel();
    });
  }

  stream<TArgs, TItem>(endpoint: StreamEndpoint<TArgs, TItem>, args: TArgs, options: StreamOptions = {}): AsyncIterableIterator<TItem> {
    if (endpoint?.kind !== 'stream') throw new DesktopError('invalid_endpoint_kind', 'A stream endpoint is required.');
    return this.openStream<TArgs, TItem>(endpoint, args, false, options);
  }

  binary<TArgs>(endpoint: BinaryEndpoint<TArgs>, args: TArgs, options: StreamOptions = {}): AsyncIterableIterator<Uint8Array> {
    if (endpoint?.kind !== 'binary') throw new DesktopError('invalid_endpoint_kind', 'A binary endpoint is required.');
    return this.openStream<TArgs, Uint8Array>(endpoint, args, true, options);
  }

  uploadStream<TArgs, TItem>(endpoint: UploadStreamEndpoint<TArgs, TItem>, args: TArgs, source: UploadSource,
    options: StreamOptions = {}): AsyncIterableIterator<TItem> {
    if (endpoint?.kind !== 'uploadStream') throw new DesktopError('invalid_endpoint_kind', 'An upload stream endpoint is required.');
    this.validateSource(source);
    return this.openStream<TArgs, TItem>(endpoint, args, false, options, source);
  }

  uploadBinary<TArgs>(endpoint: UploadBinaryEndpoint<TArgs>, args: TArgs, source: UploadSource,
    options: StreamOptions = {}): AsyncIterableIterator<Uint8Array> {
    if (endpoint?.kind !== 'uploadBinary') throw new DesktopError('invalid_endpoint_kind', 'An upload binary endpoint is required.');
    this.validateSource(source);
    return this.openStream<TArgs, Uint8Array>(endpoint, args, true, options, source);
  }

  private validateSource(source: UploadSource): void {
    if (!source || (!(source instanceof ArrayBuffer) && typeof (source as AsyncIterable<Uint8Array>)[Symbol.asyncIterator] !== 'function' &&
        typeof (source as Iterable<Uint8Array>)[Symbol.iterator] !== 'function')) {
      throw new DesktopError('invalid_args', 'An upload byte source is required.');
    }
  }

  upload<TArgs, TResult>(endpoint: UploadEndpoint<TArgs, TResult>, args: TArgs, source: UploadSource,
    options: InvokeOptions = {}): Promise<TResult> {
    if (this.closed) return Promise.reject(this.closed);
    if (options.signal?.aborted) return Promise.reject(new DesktopError('cancelled', 'The upload was cancelled before admission.'));
    if (this.pending.size + this.streams.size + this.uploads.size >= this.maxInFlight) return Promise.reject(new DesktopError('busy', 'The desktop request limit was reached.'));
    const id = `${this.idPrefix}:${++this.nextId}`;
    let envelope: string;
    try {
      if (endpoint?.kind !== 'upload') throw new DesktopError('invalid_endpoint_kind', 'An upload endpoint is required.');
      defineEndpoint(endpoint.id);
      this.validateSource(source);
      jsonValue(args, new Set(), 2);
      envelope = JSON.stringify({ type: 'upload', version: 1, id, endpoint: endpoint.id, args, epoch: this.epoch });
      this.checkEnvelope(endpoint.id, envelope);
    } catch (error) {
      return Promise.reject(error instanceof DesktopError ? error : new DesktopError('invalid_args', 'Upload arguments could not be serialized.'));
    }
    const upload = this.createUpload<TResult>(id, source, () => this.uploads.delete(id));
    this.uploads.set(id, upload as DesktopUpload<unknown>);
    upload.bind(options.signal);
    if (this.uploads.has(id)) {
      try { this.bridge!.postMessage(envelope); }
      catch { this.fail(new DesktopError('transport_error', 'The desktop upload transport failed.')); }
    }
    return upload.result;
  }

  private createUpload<T>(id: string, source: UploadSource, release: () => void): DesktopUpload<T> {
    return new DesktopUpload<T>(source, (type, fields) => {
      try { this.bridge!.postMessage(JSON.stringify({ type, version: 1, id, epoch: this.epoch, ...fields })); }
      catch { this.fail(new DesktopError('transport_error', 'The desktop upload transport failed.')); }
    }, release);
  }

  private openStream<TArgs, TItem>(endpoint: { readonly id: string }, args: TArgs, binary: boolean,
    options: StreamOptions, source?: UploadSource): AsyncIterableIterator<TItem> {
    if (this.closed) throw this.closed;
    if (options.signal?.aborted) throw new DesktopError('cancelled', 'The stream was cancelled before admission.');
    if (this.pending.size + this.streams.size + this.uploads.size >= this.maxInFlight) throw new DesktopError('busy', 'The desktop request limit was reached.');
    const capacity = options.bufferSize ?? 8;
    if (!Number.isInteger(capacity) || capacity < 1 || capacity > 32) throw new DesktopError('invalid_options', 'bufferSize must be from 1 to 32.');
    defineEndpoint(endpoint.id);
    const id = `${this.idPrefix}:${++this.nextId}`;
    let envelope: string;
    try {
      jsonValue(args, new Set(), 2);
      envelope = JSON.stringify({ type: source === undefined ? 'stream' : 'duplex', version: 1, id, endpoint: endpoint.id, args,
        epoch: this.epoch, credits: capacity, ...(binary ? { binaryBytes: true } : {}) });
    } catch (error) {
      throw error instanceof DesktopError ? error : new DesktopError('invalid_args', 'Arguments could not be serialized.');
    }
    this.checkEnvelope(endpoint.id, envelope);
    const stream = new DesktopStream<TItem>(capacity, binary, (type, sequence) => {
      try { this.bridge!.postMessage(JSON.stringify({ type, version: 1, id, epoch: this.epoch,
        ...(sequence === undefined ? {} : { sequence }) })); }
      catch { this.fail(new DesktopError('transport_error', 'The desktop stream transport failed.')); }
    }, () => {
      this.streams.delete(id);
      this.streamInputs.get(id)?.finishInput();
    });
    this.streams.set(id, stream as DesktopStream<unknown>);
    if (source !== undefined) {
      const upload = this.createUpload<void>(id, source, () => this.streamInputs.delete(id));
      this.streamInputs.set(id, upload);
      void upload.result.catch(error => stream.fail(error));
    }
    stream.bind(options.signal);
    if (!this.streams.has(id)) return stream;
    try { this.bridge!.postMessage(envelope); }
    catch { this.fail(new DesktopError('transport_error', 'The desktop stream transport failed.')); }
    return stream;
  }

  /** Releases the subscription, requests cancellation and rejects outstanding calls. */
  dispose(): void {
    if (this.closed) return;
    for (const id of [...this.pending.keys(), ...this.streams.keys(), ...this.uploads.keys()]) {
      try { this.bridge!.postMessage(JSON.stringify({ type: 'cancel', version: 1, id,
        epoch: this.epoch })); }
      catch { break; }
    }
    this.fail(new DesktopError('disposed', 'The desktop client was disposed.'));
  }

  private receive(message: unknown): void {
    if (!record(message) || message.version !== 1 || message.epoch !== this.epoch || this.closed) return;
    if (message.type === 'closed') {
      this.fail(new DesktopError('document_closed', 'The desktop document session was closed.'));
      return;
    }
    if ((message.type === 'stream-item' || message.type === 'stream-end') && typeof message.id === 'string') {
      this.streams.get(message.id)?.receive(message);
      return;
    }
    if ((message.type === 'upload-ready' || message.type === 'upload-credit' || message.type === 'result') && typeof message.id === 'string') {
      const upload = this.uploads.get(message.id) ?? (message.type !== 'result' ? this.streamInputs.get(message.id) : undefined);
      if (upload) { upload.receive(message); return; }
    }
    if (message.type !== 'result' || typeof message.id !== 'string') return;
    const pending = this.pending.get(message.id);
    if (!pending) return;
    this.pending.delete(message.id);
    pending.removeAbort();
    if (message.ok === true && Object.hasOwn(message, 'value')) pending.resolve(message.value);
    else if (message.ok === false && record(message.error) && typeof message.error.code === 'string' &&
        typeof message.error.message === 'string') pending.reject(new DesktopError(message.error.code, message.error.message));
    else pending.reject(new DesktopError('protocol_error', 'The desktop host returned an invalid result.'));
  }

  private fail(error: DesktopError): void {
    if (this.closed) return;
    this.closed = error;
    try { this.unsubscribe?.(); } catch { /* All pending calls must still terminate. */ }
    this.unsubscribe = undefined;
    const pending = [...this.pending.values()];
    this.pending.clear();
    for (const item of pending) { item.removeAbort(); item.reject(error); }
    const streams = [...this.streams.values()];
    this.streams.clear();
    for (const stream of streams) stream.fail(error);
    const uploads = [...this.uploads.values()]; this.uploads.clear();
    for (const upload of uploads) upload.fail(error);
  }
}

/** Optional bridge injection is for hosts/tests; native ingress remains the authority. */
export function createDesktopClient(bridge: DesktopBridge | undefined = installedBridge(), options: DesktopClientOptions = {}): DesktopClient {
  return new DesktopClient(bridge, options);
}

/** Waits for native document activation without polling or missing its readiness event. */
export function connectDesktopClient(options: ConnectOptions = {}): Promise<DesktopClient> {
  try { requestLimit(options); } catch (error) { return Promise.reject(error); }
  const timeoutMs = options.timeoutMs ?? 10000;
  if (!Number.isFinite(timeoutMs) || timeoutMs < 0 || timeoutMs > 2147483647) {
    return Promise.reject(new DesktopError('invalid_options', 'timeoutMs must be from 0 to 2147483647.'));
  }
  if (options.signal?.aborted) return Promise.reject(new DesktopError('cancelled', 'The connection was cancelled.'));
  const initial = installedBridge();
  if (initial && initial.active !== false) {
    const error = bridgeError(initial);
    if (error) return Promise.reject(error);
    try { return Promise.resolve(new DesktopClient(initial, options)); }
    catch (error) { return Promise.reject(error); }
  }
  if (typeof globalThis.addEventListener !== 'function') {
    return Promise.reject(new DesktopError('unavailable', 'The NetWiv desktop bridge is unavailable.'));
  }
  return new Promise((resolve, reject) => {
    let finished = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    const finish = (error?: DesktopError) => {
      if (finished) return;
      const bridge = installedBridge();
      if (!error && (!bridge || bridge.active === false)) return; // Readiness requires a live activation.
      finished = true;
      globalThis.removeEventListener('netwiv:desktop-ready', ready);
      globalThis.removeEventListener('pagehide', closed);
      options.signal?.removeEventListener('abort', cancel);
      if (timer !== undefined) clearTimeout(timer);
      error ??= bridgeError(bridge!);
      if (error) reject(error);
      else {
        try { resolve(new DesktopClient(bridge, options)); }
        catch (error) { reject(error); }
      }
    };
    const ready = () => finish();
    const cancel = () => finish(new DesktopError('cancelled', 'The connection was cancelled.'));
    const closed = () => finish(new DesktopError('document_closed', 'The desktop document session was closed.'));
    globalThis.addEventListener('netwiv:desktop-ready', ready);
    globalThis.addEventListener('pagehide', closed);
    options.signal?.addEventListener('abort', cancel, { once: true });
    timer = setTimeout(() => finish(new DesktopError('unavailable', 'The desktop bridge activation timed out.')), timeoutMs);
    if (options.signal?.aborted) cancel();
    else ready(); // Activation may have completed between the initial read and subscription.
  });
}

export * from './desktop.js';
export * from './extensions.js';
