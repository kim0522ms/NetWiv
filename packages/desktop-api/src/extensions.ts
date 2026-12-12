import { DesktopClient, DesktopError, defineEndpoint, defineStreamEndpoint, defineBinaryEndpoint,
  type InvokeOptions, type StreamOptions } from './index.js';
import type { JsonValue } from './desktop.js';

/** Factories require the ID passed to the corresponding .NET plugin. They never register or grant it. */
function namespace(prefix: string): (operation: string) => string {
  if (typeof prefix !== 'string' || !/^[A-Za-z0-9._-]{1,128}$/.test(prefix)) {
    throw new DesktopError('invalid_args', 'An explicit host plugin ID is required.');
  }
  return operation => `${prefix}.${operation}`;
}

function encode(bytes: Uint8Array): string {
  if (!(bytes instanceof Uint8Array)) throw new DesktopError('invalid_args', 'A Uint8Array is required.');
  let binary = '';
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary);
}
function decode(value: string): Uint8Array {
  try {
    if (typeof value !== 'string') throw new Error();
    const binary = atob(value);
    if (btoa(binary) !== value) throw new Error();
    return Uint8Array.from(binary, character => character.charCodeAt(0));
  } catch { throw new DesktopError('protocol_error', 'The plugin returned invalid base64 bytes.'); }
}

/** Decimal strings preserve the entire .NET Int64 range. Numbers are intentionally rejected. */
export function extensionInt64(value: string | bigint): string {
  const text = typeof value === 'bigint' ? value.toString() : value;
  if (typeof text !== 'string' || !/^(?:0|-[1-9][0-9]*|[1-9][0-9]*)$/.test(text) || text.length > 20) {
    throw new DesktopError('invalid_args', 'A canonical Int64 decimal string or bigint is required.');
  }
  const integer = BigInt(text);
  if (integer < -9223372036854775808n || integer > 9223372036854775807n) {
    throw new DesktopError('invalid_args', 'The value exceeds Int64.');
  }
  return text;
}

/** The source is admitted immediately. return()/throw()/mapper failure always release that source, even before next(). */
function mapped<T, U>(source: AsyncIterableIterator<T>, convert: (value: T) => U, finished?: () => void): AsyncIterableIterator<U> {
  let ended = false;
  const finish = () => { if (!ended) { ended = true; finished?.(); } };
  return {
    [Symbol.asyncIterator]() { return this; },
    async next() {
      if (ended) return { done: true, value: undefined };
      try {
        const item = await source.next();
        if (item.done) { finish(); return { done: true, value: undefined }; }
        return { done: false, value: convert(item.value) };
      } catch (error) {
        try { await source.return?.(); } finally { finish(); }
        throw error;
      }
    },
    async return() {
      try { if (!ended) await source.return?.(); }
      finally { finish(); }
      return { done: true, value: undefined };
    },
    async throw(error?: unknown) {
      try { if (!ended) await source.return?.(); }
      finally { finish(); }
      throw error;
    },
  };
}

export interface ExtensionFileEntry { readonly name: string; readonly isDirectory: boolean; readonly length: string | null }
export interface ExtensionFileMetadata {
  readonly path: string; readonly kind: 'File' | 'Directory' | 'SymbolicLink'; readonly length: string | null;
  readonly createdUtc: string | null; readonly modifiedUtc: string | null; readonly isReadOnly: boolean;
}
/** Native WatcherChangeTypes flags. Events are raw OS notifications; overflow terminates with an error. */
export const FileChangeKind = Object.freeze({ Created: 1, Deleted: 2, Changed: 4, Renamed: 8, All: 15 });
export interface ExtensionFileChange { readonly kind: number; readonly path: string; readonly previousPath: string | null }
export const ExtensionFileMode = Object.freeze({ CreateNew: 1, Create: 2, Open: 3, OpenOrCreate: 4, Truncate: 5, Append: 6 });
export const ExtensionFileAccess = Object.freeze({ Read: 1, Write: 2, ReadWrite: 3 });
export const ExtensionSeekOrigin = Object.freeze({ Begin: 0, Current: 1, End: 2 });
type Path = { path: string };
type Token = { token: string };
type Copy = { source: string; destination: string; overwrite: boolean };

/** One host-captured filesystem scope. Relative paths never select a root or grant access. */
export function createFileSystemClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  const endpoints = Object.freeze({
    read: defineBinaryEndpoint<Path>(id('read')), write: defineEndpoint<Path & { data: string }, boolean>(id('write')),
    list: defineEndpoint<Path, ExtensionFileEntry[]>(id('list')), mkdir: defineEndpoint<Path, boolean>(id('mkdir')),
    deleteFile: defineEndpoint<Path, boolean>(id('deleteFile')), deleteDirectory: defineEndpoint<Path, boolean>(id('deleteDirectory')),
    move: defineEndpoint<Copy, boolean>(id('move')), watch: defineStreamEndpoint<Path & { recursive: boolean }, ExtensionFileChange>(id('watch')),
    stat: defineEndpoint<Path, ExtensionFileMetadata>(id('stat')), lstat: defineEndpoint<Path, ExtensionFileMetadata>(id('lstat')),
    size: defineEndpoint<Path & { recursive: boolean }, string>(id('size')), listTree: defineEndpoint<Path, ExtensionFileMetadata[]>(id('listTree')),
    copy: defineEndpoint<Copy, boolean>(id('copy')), copyTree: defineEndpoint<Copy, boolean>(id('copyTree')),
    removeTree: defineEndpoint<Path, boolean>(id('removeTree')), truncate: defineEndpoint<Path & { length: string }, boolean>(id('truncate')),
  });
  return {
    endpoints,
    read: (path: string, options?: StreamOptions) => client.binary(endpoints.read, { path }, options),
    async readText(path: string, options?: StreamOptions & { encoding?: string }): Promise<string> {
      const decoder = new TextDecoder(options?.encoding);
      let text = '';
      for await (const bytes of client.binary(endpoints.read, { path }, options))
        text += decoder.decode(bytes, { stream: true });
      return text + decoder.decode();
    },
    writeText: (path: string, text: string, options?: InvokeOptions) =>
      client.invoke(endpoints.write, { path, data: encode(new TextEncoder().encode(text)) }, options),
    write: (path: string, data: Uint8Array, options?: InvokeOptions) => client.invoke(endpoints.write, { path, data: encode(data) }, options),
    list: (path = '.', options?: InvokeOptions) => client.invoke(endpoints.list, { path }, options),
    mkdir: (path: string, options?: InvokeOptions) => client.invoke(endpoints.mkdir, { path }, options),
    deleteFile: (path: string, options?: InvokeOptions) => client.invoke(endpoints.deleteFile, { path }, options),
    deleteDirectory: (path: string, options?: InvokeOptions) => client.invoke(endpoints.deleteDirectory, { path }, options),
    move: (source: string, destination: string, overwrite = false, options?: InvokeOptions) => client.invoke(endpoints.move, { source, destination, overwrite }, options),
    watch: (path = '.', recursive = false, options?: StreamOptions) => client.stream(endpoints.watch, { path, recursive }, options),
    stat: (path: string, options?: InvokeOptions) => client.invoke(endpoints.stat, { path }, options),
    lstat: (path: string, options?: InvokeOptions) => client.invoke(endpoints.lstat, { path }, options),
    size: (path: string, recursive = false, options?: InvokeOptions) => client.invoke(endpoints.size, { path, recursive }, options),
    listTree: (path = '.', options?: InvokeOptions) => client.invoke(endpoints.listTree, { path }, options),
    copy: (source: string, destination: string, overwrite = false, options?: InvokeOptions) => client.invoke(endpoints.copy, { source, destination, overwrite }, options),
    copyTree: (source: string, destination: string, overwrite = false, options?: InvokeOptions) => client.invoke(endpoints.copyTree, { source, destination, overwrite }, options),
    removeTree: (path: string, options?: InvokeOptions) => client.invoke(endpoints.removeTree, { path }, options),
    truncate: (path: string, length: string | bigint, options?: InvokeOptions) => client.invoke(endpoints.truncate, { path, length: extensionInt64(length) }, options),
  };
}

class ExtensionResource {
  private closing: Promise<void> | undefined;
  protected closed = false;
  constructor(private readonly release: () => Promise<unknown>) { }
  protected check(): void { if (this.closed) throw new DesktopError('disposed', 'The plugin resource is closed.'); }
  close(): Promise<void> {
    if (this.closing) return this.closing;
    if (this.closed) return Promise.resolve();
    this.closed = true;
    return this.closing = this.release().then(() => {});
  }
  dispose(): Promise<void> { return this.close(); }
}

export interface ExtensionDisposable { close(): Promise<void>; dispose(): Promise<void> }
export interface ExtensionFileHandle extends ExtensionDisposable {
  read(count: number, options?: InvokeOptions): Promise<Uint8Array>;
  write(data: Uint8Array, options?: InvokeOptions): Promise<boolean>;
  seek(offset: string | bigint, origin?: number, options?: InvokeOptions): Promise<string>;
  length(options?: InvokeOptions): Promise<string>;
  truncate(length: string | bigint, options?: InvokeOptions): Promise<boolean>;
  flush(options?: InvokeOptions): Promise<boolean>;
}

export function createFileHandleClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  const endpoints = Object.freeze({
    open: defineEndpoint<Path & { mode: number; access: number }, Token>(id('open')),
    read: defineEndpoint<Token & { count: number }, string>(id('read')),
    write: defineEndpoint<Token & { data: string }, boolean>(id('write')),
    seek: defineEndpoint<Token & { offset: string; origin: number }, string>(id('seek')),
    length: defineEndpoint<Token, string>(id('length')), truncate: defineEndpoint<Token & { length: string }, boolean>(id('truncate')),
    flush: defineEndpoint<Token, boolean>(id('flush')), close: defineEndpoint<Token, boolean>(id('close')),
  });
  return { endpoints, async open(path: string, settings: { mode?: number; access?: number } = {}, options?: InvokeOptions): Promise<ExtensionFileHandle> {
    const token = await client.invoke(endpoints.open, { path, mode: settings.mode ?? ExtensionFileMode.Open, access: settings.access ?? ExtensionFileAccess.Read }, options);
    return new class extends ExtensionResource {
      constructor() { super(() => client.invoke(endpoints.close, token)); }
      async read(count: number, options?: InvokeOptions): Promise<Uint8Array> {
        this.check();
        if (!Number.isInteger(count) || count < 0 || count > 65536) throw new DesktopError('invalid_args', 'Read count must be from 0 to 65536.');
        return decode(await client.invoke(endpoints.read, { ...token, count }, options));
      }
      write(data: Uint8Array, options?: InvokeOptions) { this.check(); return client.invoke(endpoints.write, { ...token, data: encode(data) }, options); }
      seek(offset: string | bigint, origin: number = ExtensionSeekOrigin.Begin, options?: InvokeOptions) {
        this.check(); return client.invoke(endpoints.seek, { ...token, offset: extensionInt64(offset), origin }, options);
      }
      length(options?: InvokeOptions) { this.check(); return client.invoke(endpoints.length, token, options); }
      truncate(length: string | bigint, options?: InvokeOptions) { this.check(); return client.invoke(endpoints.truncate, { ...token, length: extensionInt64(length) }, options); }
      flush(options?: InvokeOptions) { this.check(); return client.invoke(endpoints.flush, token, options); }
    }();
  } };
}

export interface ExtensionHttpRequest { readonly method: string; readonly destination: string; readonly body?: Uint8Array; readonly headers?: Readonly<Record<string, string>> }
export type ExtensionHttpEvent =
  | { readonly kind: 'headers'; readonly status: number; readonly destination: string; readonly headers: Readonly<Record<string, readonly string[]>> }
  | { readonly kind: 'body'; readonly data: Uint8Array };
type HttpWireEvent = { kind: string; status: number | null; destination: string | null; headers: Record<string, string[]> | null; data: string | null };
export function createHttpClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  const endpoints = Object.freeze({ send: defineStreamEndpoint<{ method: string; destination: string; body: string | null; headers: Readonly<Record<string, string>> | null }, HttpWireEvent>(id('send')) });
  return { endpoints, send(request: ExtensionHttpRequest, options?: StreamOptions): AsyncIterableIterator<ExtensionHttpEvent> {
    return mapped(client.stream(endpoints.send, { method: request.method, destination: request.destination,
      body: request.body === undefined ? null : encode(request.body), headers: request.headers ?? null }, options), event => {
      if (event.kind === 'headers' && event.status !== null && event.destination !== null && event.headers !== null) {
        return { kind: 'headers', status: event.status, destination: event.destination, headers: event.headers };
      }
      if (event.kind === 'body' && event.data !== null) return { kind: 'body', data: decode(event.data) };
      throw new DesktopError('protocol_error', 'The HTTP plugin returned an invalid event.');
    });
  } };
}

export interface ExtensionProcessResult { readonly exitCode: number; readonly standardOutput: Uint8Array; readonly standardError: Uint8Array }
export type ExtensionProcessEvent = { readonly kind: 'stdout' | 'stderr'; readonly data: Uint8Array } | { readonly kind: 'exit'; readonly exitCode: number };
export function createProcessClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  type Request = { alias: string; arguments: readonly string[] };
  const endpoints = Object.freeze({
    run: defineEndpoint<Request, { exitCode: number; standardOutput: string; standardError: string }>(id('run')),
    output: defineStreamEndpoint<Request, { kind: string; data: string | null; exitCode: number | null }>(id('output')),
  });
  return { endpoints,
    async run(alias: string, args: readonly string[] = [], options?: InvokeOptions): Promise<ExtensionProcessResult> {
      const result = await client.invoke(endpoints.run, { alias, arguments: args }, options);
      return { exitCode: result.exitCode, standardOutput: decode(result.standardOutput), standardError: decode(result.standardError) };
    },
    output(alias: string, args: readonly string[] = [], options?: StreamOptions): AsyncIterableIterator<ExtensionProcessEvent> {
      return mapped(client.stream(endpoints.output, { alias, arguments: args }, options), event => {
        if ((event.kind === 'stdout' || event.kind === 'stderr') && event.data !== null) return { kind: event.kind, data: decode(event.data) };
        if (event.kind === 'exit' && event.exitCode !== null) return { kind: 'exit', exitCode: event.exitCode };
        throw new DesktopError('protocol_error', 'The process plugin returned an invalid event.');
      });
    },
  };
}

export function createJsonStoreClient<T extends JsonValue = JsonValue>(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  const endpoints = Object.freeze({ load: defineEndpoint<Record<string, never>, T>(id('load')), save: defineEndpoint<T, T>(id('save')) });
  return { endpoints, load: (options?: InvokeOptions) => client.invoke(endpoints.load, {}, options),
    save: (value: T, options?: InvokeOptions) => client.invoke(endpoints.save, value, options) };
}

export interface ExtensionSharedStore extends ExtensionDisposable {
  get(key: string, options?: InvokeOptions): Promise<{ exists: boolean; value: JsonValue }>;
  set(key: string, value: JsonValue, options?: InvokeOptions): Promise<boolean>;
  delete(key: string, options?: InvokeOptions): Promise<boolean>;
  snapshot(options?: InvokeOptions): Promise<Record<string, JsonValue>>;
  keys(options?: InvokeOptions): Promise<string[]>;
  clear(options?: InvokeOptions): Promise<boolean>;
  reset(options?: InvokeOptions): Promise<boolean>;
  save(options?: InvokeOptions): Promise<boolean>;
  status(options?: InvokeOptions): Promise<{ dirty: boolean; saveFailed: boolean }>;
}
export function createSharedStoreClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  const endpoints = Object.freeze({
    open: defineEndpoint<{ alias: string }, Token>(id('open')),
    get: defineEndpoint<Token & { key: string }, { exists: boolean; value: JsonValue }>(id('get')),
    set: defineEndpoint<Token & { key: string; value: JsonValue }, boolean>(id('set')),
    delete: defineEndpoint<Token & { key: string }, boolean>(id('delete')),
    snapshot: defineEndpoint<Token, Record<string, JsonValue>>(id('snapshot')), keys: defineEndpoint<Token, string[]>(id('keys')),
    clear: defineEndpoint<Token, boolean>(id('clear')), reset: defineEndpoint<Token, boolean>(id('reset')),
    save: defineEndpoint<Token, boolean>(id('save')), status: defineEndpoint<Token, { dirty: boolean; saveFailed: boolean }>(id('status')),
    close: defineEndpoint<Token, boolean>(id('close')),
  });
  return { endpoints, async open(alias: string, options?: InvokeOptions): Promise<ExtensionSharedStore> {
    const token = await client.invoke(endpoints.open, { alias }, options);
    return new class extends ExtensionResource {
      constructor() { super(() => client.invoke(endpoints.close, token)); }
      get(key: string, options?: InvokeOptions) { this.check(); return client.invoke(endpoints.get, { ...token, key }, options); }
      set(key: string, value: JsonValue, options?: InvokeOptions) { this.check(); return client.invoke(endpoints.set, { ...token, key, value }, options); }
      delete(key: string, options?: InvokeOptions) { this.check(); return client.invoke(endpoints.delete, { ...token, key }, options); }
      snapshot(options?: InvokeOptions) { this.check(); return client.invoke(endpoints.snapshot, token, options); }
      keys(options?: InvokeOptions) { this.check(); return client.invoke(endpoints.keys, token, options); }
      clear(options?: InvokeOptions) { this.check(); return client.invoke(endpoints.clear, token, options); }
      reset(options?: InvokeOptions) { this.check(); return client.invoke(endpoints.reset, token, options); }
      save(options?: InvokeOptions) { this.check(); return client.invoke(endpoints.save, token, options); }
      status(options?: InvokeOptions) { this.check(); return client.invoke(endpoints.status, token, options); }
    }();
  } };
}

export type ExtensionSqlValue = { readonly kind: 'null' } | { readonly kind: 'integer'; readonly integer: string }
  | { readonly kind: 'real'; readonly real: number } | { readonly kind: 'text'; readonly text: string } | { readonly kind: 'blob'; readonly blob: Uint8Array };
export interface ExtensionSqlCommand { readonly sql: string; readonly parameters?: readonly ExtensionSqlValue[] }
export interface ExtensionSqlExecution { readonly changes: number; readonly lastInsertRowId: string }
interface SqlWireValue { kind: string; integer?: string | null; real?: number | null; text?: string | null; blob?: string | null }
function sqlWire(value: ExtensionSqlValue): SqlWireValue {
  switch (value.kind) {
    case 'integer': return { kind: value.kind, integer: extensionInt64(value.integer) };
    case 'blob': return { kind: value.kind, blob: encode(value.blob) };
    default: return value;
  }
}
function sqlValue(value: SqlWireValue): ExtensionSqlValue {
  switch (value.kind) {
    case 'null': return { kind: 'null' };
    case 'integer': if (typeof value.integer === 'string') return { kind: 'integer', integer: extensionInt64(value.integer) }; break;
    case 'real': if (typeof value.real === 'number') return { kind: 'real', real: value.real }; break;
    case 'text': if (typeof value.text === 'string') return { kind: 'text', text: value.text }; break;
    case 'blob': if (typeof value.blob === 'string') return { kind: 'blob', blob: decode(value.blob) }; break;
  }
  throw new DesktopError('protocol_error', 'The SQLite plugin returned an invalid value.');
}
export function createSqliteClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  type Command = { sql: string; parameters: SqlWireValue[] };
  const command = (value: ExtensionSqlCommand): Command => ({ sql: value.sql, parameters: (value.parameters ?? []).map(sqlWire) });
  const endpoints = Object.freeze({ query: defineEndpoint<Command, { rows: Record<string, SqlWireValue>[] }>(id('query')),
    execute: defineEndpoint<Command, ExtensionSqlExecution>(id('execute')), transaction: defineEndpoint<Command[], ExtensionSqlExecution[]>(id('transaction')) });
  return { endpoints,
    async query(request: ExtensionSqlCommand, options?: InvokeOptions): Promise<Record<string, ExtensionSqlValue>[]> {
      const result = await client.invoke(endpoints.query, command(request), options);
      return result.rows.map(row => Object.fromEntries(Object.entries(row).map(([name, value]) => [name, sqlValue(value)])));
    },
    /** Requires a host-registered writable SqlitePlugin endpoint and an explicit grant. */
    execute: (request: ExtensionSqlCommand, options?: InvokeOptions) => client.invoke(endpoints.execute, command(request), options),
    transaction: (requests: readonly ExtensionSqlCommand[], options?: InvokeOptions) => client.invoke(endpoints.transaction, requests.map(command), options),
  };
}

export interface ExtensionSocketMessage { readonly kind: 'text' | 'binary' | 'close'; readonly data: Uint8Array; readonly closeStatus: number | null; readonly endOfMessage: boolean }
export interface ExtensionSocket extends ExtensionDisposable {
  send(data: Uint8Array, text?: boolean, options?: InvokeOptions): Promise<boolean>;
  receive(options?: StreamOptions): AsyncIterableIterator<ExtensionSocketMessage>;
}
export function createWebSocketClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  const endpoints = Object.freeze({ connect: defineEndpoint<{ destination: string }, Token>(id('connect')),
    send: defineEndpoint<Token & { data: string; text: boolean }, boolean>(id('send')),
    receive: defineStreamEndpoint<Token, { kind: 'text' | 'binary' | 'close'; data: string; closeStatus: number | null; endOfMessage: boolean }>(id('receive')),
    close: defineEndpoint<Token, boolean>(id('close')) });
  return { endpoints, async connect(destination: string, options?: InvokeOptions): Promise<ExtensionSocket> {
    const token = await client.invoke(endpoints.connect, { destination }, options);
    let receiver: AsyncIterableIterator<ExtensionSocketMessage> | undefined;
    let source: AsyncIterableIterator<{ kind: 'text' | 'binary' | 'close'; data: string; closeStatus: number | null; endOfMessage: boolean }> | undefined;
    let removeReceiveAbort: (() => void) | undefined;
    return new class extends ExtensionResource {
      constructor() { super(async () => {
        removeReceiveAbort?.(); removeReceiveAbort = undefined;
        try { await client.invoke(endpoints.close, token); } finally { await source?.return?.(); }
      }); }
      send(data: Uint8Array, text = false, options?: InvokeOptions) { this.check(); return client.invoke(endpoints.send, { ...token, data: encode(data), text }, options); }
      /** Bytes may be chunks of one message; endOfMessage identifies its final chunk. One receiver owns the native socket. */
      receive(options?: StreamOptions): AsyncIterableIterator<ExtensionSocketMessage> {
        this.check();
        if (receiver) throw new DesktopError('busy', 'The socket already has a receiver.');
        try { source = client.stream(endpoints.receive, token, options); }
        catch (error) {
          // A connected token exists even when a receive request never reaches native admission.
          // Preserve the receive error; close() retains the cleanup result for explicit observation.
          void this.close().catch(() => {});
          throw error;
        }
        if (options?.signal) {
          const abort = () => { void this.close().catch(() => {}); };
          options.signal.addEventListener('abort', abort, { once: true });
          removeReceiveAbort = () => options.signal!.removeEventListener('abort', abort);
          if (options.signal.aborted) abort();
        }
        const messages = source;
        receiver = {
          [Symbol.asyncIterator]() { return this; },
          next: async () => {
            try {
              const item = await messages.next();
              // Successful native completion runs ReceiveAsync's finally and removes its token.
              if (item.done) { this.closed = true; removeReceiveAbort?.(); removeReceiveAbort = undefined; }
              return item.done ? item : { done: false, value: { ...item.value, data: decode(item.value.data) } };
            } catch (error) {
              // A denied/cancelled receive does not prove its iterator ever owned the token.
              try { await this.close(); } catch { /* close() preserves this rejection for the caller. */ }
              throw error;
            }
          },
        };
        // Close the token before cancelling an unstarted receiver: native enumeration may not yet own it.
        receiver.return = async () => { try { await this.close(); } finally { await messages.return?.(); } return { done: true, value: undefined }; };
        receiver.throw = async error => { try { await receiver!.return!(); } finally { throw error; } };
        return receiver;
      }
    }();
  } };
}

export interface ExtensionFileTransferRequest { readonly destination: string; readonly path: string; readonly method?: string; readonly headers?: Readonly<Record<string, string>> }
export interface ExtensionFileTransferEvent {
  readonly kind: 'progress' | 'complete'; readonly transferred: string; readonly total: string | null; readonly attempt: number;
  readonly status: number | null; readonly destination: string | null;
}
export function createFileTransferClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  type Request = { destination: string; path: string; method: string; headers: Readonly<Record<string, string>> | null };
  const request = (value: ExtensionFileTransferRequest): Request => ({ destination: value.destination, path: value.path, method: value.method ?? 'POST', headers: value.headers ?? null });
  const endpoints = Object.freeze({ download: defineStreamEndpoint<Request, ExtensionFileTransferEvent>(id('download')),
    upload: defineStreamEndpoint<Request, ExtensionFileTransferEvent>(id('upload')) });
  return { endpoints,
    download: (value: ExtensionFileTransferRequest, options?: StreamOptions) => client.stream(endpoints.download, request(value), options),
    /** Native reads the host-scoped file; this is not a guest byte-upload endpoint. */
    upload: (value: ExtensionFileTransferRequest, options?: StreamOptions) => client.stream(endpoints.upload, request(value), options),
  };
}

export interface ExtensionEnvironment {
  readonly operatingSystem: string; readonly architecture: string; readonly runtimeVersion: string; readonly newLine: string;
  readonly osVersion: string; readonly locale: string; readonly uiLocale: string;
}
export interface ExtensionArguments { readonly options: Readonly<Record<string, readonly string[]>>; readonly positionals: readonly string[]; readonly commandPath: readonly string[] }
export const ExtensionLogLevel = Object.freeze({ Trace: 0, Debug: 1, Information: 2, Warning: 3, Error: 4, Critical: 5 });
export function createUtilityClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  const endpoints = Object.freeze({ environment: defineEndpoint<Record<string, never>, ExtensionEnvironment>(id('environment')),
    arguments: defineEndpoint<Record<string, never>, ExtensionArguments>(id('arguments')),
    log: defineEndpoint<{ level: number; category: string; message: string }, boolean>(id('log')) });
  return { endpoints, environment: (options?: InvokeOptions) => client.invoke(endpoints.environment, {}, options),
    arguments: (options?: InvokeOptions) => client.invoke(endpoints.arguments, {}, options),
    log: (level: number, category: string, message: string, options?: InvokeOptions) => client.invoke(endpoints.log, { level, category, message }, options) };
}

export interface ExtensionOpenSubmission { readonly submitted: boolean }
export interface ExtensionRevealSubmission extends ExtensionOpenSubmission { readonly selectionRequested: boolean }
export function createOpenerClient(client: DesktopClient, prefix: string) {
  const id = namespace(prefix);
  const endpoints = Object.freeze({ uri: defineEndpoint<{ destination: string }, ExtensionOpenSubmission>(id('uri')),
    file: defineEndpoint<Path, ExtensionOpenSubmission>(id('file')), reveal: defineEndpoint<Path, ExtensionRevealSubmission>(id('reveal')) });
  return { endpoints, uri: (destination: string, options?: InvokeOptions) => client.invoke(endpoints.uri, { destination }, options),
    /** File/reveal endpoints exist only when the host supplies a filesystem scope. */
    file: (path: string, options?: InvokeOptions) => client.invoke(endpoints.file, { path }, options),
    reveal: (path: string, options?: InvokeOptions) => client.invoke(endpoints.reveal, { path }, options) };
}
