import { DesktopError, defineEndpoint, defineStreamEndpoint, defineBinaryEndpoint } from './index.js';
/** Factories require the ID passed to the corresponding .NET plugin. They never register or grant it. */
function namespace(prefix) {
    if (typeof prefix !== 'string' || !/^[A-Za-z0-9._-]{1,128}$/.test(prefix)) {
        throw new DesktopError('invalid_args', 'An explicit host plugin ID is required.');
    }
    return operation => `${prefix}.${operation}`;
}
function encode(bytes) {
    if (!(bytes instanceof Uint8Array))
        throw new DesktopError('invalid_args', 'A Uint8Array is required.');
    let binary = '';
    for (const byte of bytes)
        binary += String.fromCharCode(byte);
    return btoa(binary);
}
function decode(value) {
    try {
        if (typeof value !== 'string')
            throw new Error();
        const binary = atob(value);
        if (btoa(binary) !== value)
            throw new Error();
        return Uint8Array.from(binary, character => character.charCodeAt(0));
    }
    catch {
        throw new DesktopError('protocol_error', 'The plugin returned invalid base64 bytes.');
    }
}
/** Decimal strings preserve the entire .NET Int64 range. Numbers are intentionally rejected. */
export function extensionInt64(value) {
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
function mapped(source, convert, finished) {
    let ended = false;
    const finish = () => { if (!ended) {
        ended = true;
        finished?.();
    } };
    return {
        [Symbol.asyncIterator]() { return this; },
        async next() {
            if (ended)
                return { done: true, value: undefined };
            try {
                const item = await source.next();
                if (item.done) {
                    finish();
                    return { done: true, value: undefined };
                }
                return { done: false, value: convert(item.value) };
            }
            catch (error) {
                try {
                    await source.return?.();
                }
                finally {
                    finish();
                }
                throw error;
            }
        },
        async return() {
            try {
                if (!ended)
                    await source.return?.();
            }
            finally {
                finish();
            }
            return { done: true, value: undefined };
        },
        async throw(error) {
            try {
                if (!ended)
                    await source.return?.();
            }
            finally {
                finish();
            }
            throw error;
        },
    };
}
/** Native WatcherChangeTypes flags. Events are raw OS notifications; overflow terminates with an error. */
export const FileChangeKind = Object.freeze({ Created: 1, Deleted: 2, Changed: 4, Renamed: 8, All: 15 });
export const ExtensionFileMode = Object.freeze({ CreateNew: 1, Create: 2, Open: 3, OpenOrCreate: 4, Truncate: 5, Append: 6 });
export const ExtensionFileAccess = Object.freeze({ Read: 1, Write: 2, ReadWrite: 3 });
export const ExtensionSeekOrigin = Object.freeze({ Begin: 0, Current: 1, End: 2 });
/** One host-captured filesystem scope. Relative paths never select a root or grant access. */
export function createFileSystemClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({
        read: defineBinaryEndpoint(id('read')), write: defineEndpoint(id('write')),
        list: defineEndpoint(id('list')), mkdir: defineEndpoint(id('mkdir')),
        deleteFile: defineEndpoint(id('deleteFile')), deleteDirectory: defineEndpoint(id('deleteDirectory')),
        move: defineEndpoint(id('move')), watch: defineStreamEndpoint(id('watch')),
        stat: defineEndpoint(id('stat')), lstat: defineEndpoint(id('lstat')),
        size: defineEndpoint(id('size')), listTree: defineEndpoint(id('listTree')),
        copy: defineEndpoint(id('copy')), copyTree: defineEndpoint(id('copyTree')),
        removeTree: defineEndpoint(id('removeTree')), truncate: defineEndpoint(id('truncate')),
    });
    return {
        endpoints,
        read: (path, options) => client.binary(endpoints.read, { path }, options),
        async readText(path, options) {
            const decoder = new TextDecoder(options?.encoding);
            let text = '';
            for await (const bytes of client.binary(endpoints.read, { path }, options))
                text += decoder.decode(bytes, { stream: true });
            return text + decoder.decode();
        },
        writeText: (path, text, options) => client.invoke(endpoints.write, { path, data: encode(new TextEncoder().encode(text)) }, options),
        write: (path, data, options) => client.invoke(endpoints.write, { path, data: encode(data) }, options),
        list: (path = '.', options) => client.invoke(endpoints.list, { path }, options),
        mkdir: (path, options) => client.invoke(endpoints.mkdir, { path }, options),
        deleteFile: (path, options) => client.invoke(endpoints.deleteFile, { path }, options),
        deleteDirectory: (path, options) => client.invoke(endpoints.deleteDirectory, { path }, options),
        move: (source, destination, overwrite = false, options) => client.invoke(endpoints.move, { source, destination, overwrite }, options),
        watch: (path = '.', recursive = false, options) => client.stream(endpoints.watch, { path, recursive }, options),
        stat: (path, options) => client.invoke(endpoints.stat, { path }, options),
        lstat: (path, options) => client.invoke(endpoints.lstat, { path }, options),
        size: (path, recursive = false, options) => client.invoke(endpoints.size, { path, recursive }, options),
        listTree: (path = '.', options) => client.invoke(endpoints.listTree, { path }, options),
        copy: (source, destination, overwrite = false, options) => client.invoke(endpoints.copy, { source, destination, overwrite }, options),
        copyTree: (source, destination, overwrite = false, options) => client.invoke(endpoints.copyTree, { source, destination, overwrite }, options),
        removeTree: (path, options) => client.invoke(endpoints.removeTree, { path }, options),
        truncate: (path, length, options) => client.invoke(endpoints.truncate, { path, length: extensionInt64(length) }, options),
    };
}
class ExtensionResource {
    release;
    closing;
    closed = false;
    constructor(release) {
        this.release = release;
    }
    check() { if (this.closed)
        throw new DesktopError('disposed', 'The plugin resource is closed.'); }
    close() {
        if (this.closing)
            return this.closing;
        if (this.closed)
            return Promise.resolve();
        this.closed = true;
        return this.closing = this.release().then(() => { });
    }
    dispose() { return this.close(); }
}
export function createFileHandleClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({
        open: defineEndpoint(id('open')),
        read: defineEndpoint(id('read')),
        write: defineEndpoint(id('write')),
        seek: defineEndpoint(id('seek')),
        length: defineEndpoint(id('length')), truncate: defineEndpoint(id('truncate')),
        flush: defineEndpoint(id('flush')), close: defineEndpoint(id('close')),
    });
    return { endpoints, async open(path, settings = {}, options) {
            const token = await client.invoke(endpoints.open, { path, mode: settings.mode ?? ExtensionFileMode.Open, access: settings.access ?? ExtensionFileAccess.Read }, options);
            return new class extends ExtensionResource {
                constructor() { super(() => client.invoke(endpoints.close, token)); }
                async read(count, options) {
                    this.check();
                    if (!Number.isInteger(count) || count < 0 || count > 65536)
                        throw new DesktopError('invalid_args', 'Read count must be from 0 to 65536.');
                    return decode(await client.invoke(endpoints.read, { ...token, count }, options));
                }
                write(data, options) { this.check(); return client.invoke(endpoints.write, { ...token, data: encode(data) }, options); }
                seek(offset, origin = ExtensionSeekOrigin.Begin, options) {
                    this.check();
                    return client.invoke(endpoints.seek, { ...token, offset: extensionInt64(offset), origin }, options);
                }
                length(options) { this.check(); return client.invoke(endpoints.length, token, options); }
                truncate(length, options) { this.check(); return client.invoke(endpoints.truncate, { ...token, length: extensionInt64(length) }, options); }
                flush(options) { this.check(); return client.invoke(endpoints.flush, token, options); }
            }();
        } };
}
export function createHttpClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({ send: defineStreamEndpoint(id('send')) });
    return { endpoints, send(request, options) {
            return mapped(client.stream(endpoints.send, { method: request.method, destination: request.destination,
                body: request.body === undefined ? null : encode(request.body), headers: request.headers ?? null }, options), event => {
                if (event.kind === 'headers' && event.status !== null && event.destination !== null && event.headers !== null) {
                    return { kind: 'headers', status: event.status, destination: event.destination, headers: event.headers };
                }
                if (event.kind === 'body' && event.data !== null)
                    return { kind: 'body', data: decode(event.data) };
                throw new DesktopError('protocol_error', 'The HTTP plugin returned an invalid event.');
            });
        } };
}
export function createProcessClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({
        run: defineEndpoint(id('run')),
        output: defineStreamEndpoint(id('output')),
    });
    return { endpoints,
        async run(alias, args = [], options) {
            const result = await client.invoke(endpoints.run, { alias, arguments: args }, options);
            return { exitCode: result.exitCode, standardOutput: decode(result.standardOutput), standardError: decode(result.standardError) };
        },
        output(alias, args = [], options) {
            return mapped(client.stream(endpoints.output, { alias, arguments: args }, options), event => {
                if ((event.kind === 'stdout' || event.kind === 'stderr') && event.data !== null)
                    return { kind: event.kind, data: decode(event.data) };
                if (event.kind === 'exit' && event.exitCode !== null)
                    return { kind: 'exit', exitCode: event.exitCode };
                throw new DesktopError('protocol_error', 'The process plugin returned an invalid event.');
            });
        },
    };
}
export function createJsonStoreClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({ load: defineEndpoint(id('load')), save: defineEndpoint(id('save')) });
    return { endpoints, load: (options) => client.invoke(endpoints.load, {}, options),
        save: (value, options) => client.invoke(endpoints.save, value, options) };
}
export function createSharedStoreClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({
        open: defineEndpoint(id('open')),
        get: defineEndpoint(id('get')),
        set: defineEndpoint(id('set')),
        delete: defineEndpoint(id('delete')),
        snapshot: defineEndpoint(id('snapshot')), keys: defineEndpoint(id('keys')),
        clear: defineEndpoint(id('clear')), reset: defineEndpoint(id('reset')),
        save: defineEndpoint(id('save')), status: defineEndpoint(id('status')),
        close: defineEndpoint(id('close')),
    });
    return { endpoints, async open(alias, options) {
            const token = await client.invoke(endpoints.open, { alias }, options);
            return new class extends ExtensionResource {
                constructor() { super(() => client.invoke(endpoints.close, token)); }
                get(key, options) { this.check(); return client.invoke(endpoints.get, { ...token, key }, options); }
                set(key, value, options) { this.check(); return client.invoke(endpoints.set, { ...token, key, value }, options); }
                delete(key, options) { this.check(); return client.invoke(endpoints.delete, { ...token, key }, options); }
                snapshot(options) { this.check(); return client.invoke(endpoints.snapshot, token, options); }
                keys(options) { this.check(); return client.invoke(endpoints.keys, token, options); }
                clear(options) { this.check(); return client.invoke(endpoints.clear, token, options); }
                reset(options) { this.check(); return client.invoke(endpoints.reset, token, options); }
                save(options) { this.check(); return client.invoke(endpoints.save, token, options); }
                status(options) { this.check(); return client.invoke(endpoints.status, token, options); }
            }();
        } };
}
function sqlWire(value) {
    switch (value.kind) {
        case 'integer': return { kind: value.kind, integer: extensionInt64(value.integer) };
        case 'blob': return { kind: value.kind, blob: encode(value.blob) };
        default: return value;
    }
}
function sqlValue(value) {
    switch (value.kind) {
        case 'null': return { kind: 'null' };
        case 'integer':
            if (typeof value.integer === 'string')
                return { kind: 'integer', integer: extensionInt64(value.integer) };
            break;
        case 'real':
            if (typeof value.real === 'number')
                return { kind: 'real', real: value.real };
            break;
        case 'text':
            if (typeof value.text === 'string')
                return { kind: 'text', text: value.text };
            break;
        case 'blob':
            if (typeof value.blob === 'string')
                return { kind: 'blob', blob: decode(value.blob) };
            break;
    }
    throw new DesktopError('protocol_error', 'The SQLite plugin returned an invalid value.');
}
export function createSqliteClient(client, prefix) {
    const id = namespace(prefix);
    const command = (value) => ({ sql: value.sql, parameters: (value.parameters ?? []).map(sqlWire) });
    const endpoints = Object.freeze({ query: defineEndpoint(id('query')),
        execute: defineEndpoint(id('execute')), transaction: defineEndpoint(id('transaction')) });
    return { endpoints,
        async query(request, options) {
            const result = await client.invoke(endpoints.query, command(request), options);
            return result.rows.map(row => Object.fromEntries(Object.entries(row).map(([name, value]) => [name, sqlValue(value)])));
        },
        /** Requires a host-registered writable SqlitePlugin endpoint and an explicit grant. */
        execute: (request, options) => client.invoke(endpoints.execute, command(request), options),
        transaction: (requests, options) => client.invoke(endpoints.transaction, requests.map(command), options),
    };
}
export function createWebSocketClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({ connect: defineEndpoint(id('connect')),
        send: defineEndpoint(id('send')),
        receive: defineStreamEndpoint(id('receive')),
        close: defineEndpoint(id('close')) });
    return { endpoints, async connect(destination, options) {
            const token = await client.invoke(endpoints.connect, { destination }, options);
            let receiver;
            let source;
            let removeReceiveAbort;
            return new class extends ExtensionResource {
                constructor() {
                    super(async () => {
                        removeReceiveAbort?.();
                        removeReceiveAbort = undefined;
                        try {
                            await client.invoke(endpoints.close, token);
                        }
                        finally {
                            await source?.return?.();
                        }
                    });
                }
                send(data, text = false, options) { this.check(); return client.invoke(endpoints.send, { ...token, data: encode(data), text }, options); }
                /** Bytes may be chunks of one message; endOfMessage identifies its final chunk. One receiver owns the native socket. */
                receive(options) {
                    this.check();
                    if (receiver)
                        throw new DesktopError('busy', 'The socket already has a receiver.');
                    try {
                        source = client.stream(endpoints.receive, token, options);
                    }
                    catch (error) {
                        // A connected token exists even when a receive request never reaches native admission.
                        // Preserve the receive error; close() retains the cleanup result for explicit observation.
                        void this.close().catch(() => { });
                        throw error;
                    }
                    if (options?.signal) {
                        const abort = () => { void this.close().catch(() => { }); };
                        options.signal.addEventListener('abort', abort, { once: true });
                        removeReceiveAbort = () => options.signal.removeEventListener('abort', abort);
                        if (options.signal.aborted)
                            abort();
                    }
                    const messages = source;
                    receiver = {
                        [Symbol.asyncIterator]() { return this; },
                        next: async () => {
                            try {
                                const item = await messages.next();
                                // Successful native completion runs ReceiveAsync's finally and removes its token.
                                if (item.done) {
                                    this.closed = true;
                                    removeReceiveAbort?.();
                                    removeReceiveAbort = undefined;
                                }
                                return item.done ? item : { done: false, value: { ...item.value, data: decode(item.value.data) } };
                            }
                            catch (error) {
                                // A denied/cancelled receive does not prove its iterator ever owned the token.
                                try {
                                    await this.close();
                                }
                                catch { /* close() preserves this rejection for the caller. */ }
                                throw error;
                            }
                        },
                    };
                    // Close the token before cancelling an unstarted receiver: native enumeration may not yet own it.
                    receiver.return = async () => { try {
                        await this.close();
                    }
                    finally {
                        await messages.return?.();
                    } return { done: true, value: undefined }; };
                    receiver.throw = async (error) => { try {
                        await receiver.return();
                    }
                    finally {
                        throw error;
                    } };
                    return receiver;
                }
            }();
        } };
}
export function createFileTransferClient(client, prefix) {
    const id = namespace(prefix);
    const request = (value) => ({ destination: value.destination, path: value.path, method: value.method ?? 'POST', headers: value.headers ?? null });
    const endpoints = Object.freeze({ download: defineStreamEndpoint(id('download')),
        upload: defineStreamEndpoint(id('upload')) });
    return { endpoints,
        download: (value, options) => client.stream(endpoints.download, request(value), options),
        /** Native reads the host-scoped file; this is not a guest byte-upload endpoint. */
        upload: (value, options) => client.stream(endpoints.upload, request(value), options),
    };
}
export const ExtensionLogLevel = Object.freeze({ Trace: 0, Debug: 1, Information: 2, Warning: 3, Error: 4, Critical: 5 });
export function createUtilityClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({ environment: defineEndpoint(id('environment')),
        arguments: defineEndpoint(id('arguments')),
        log: defineEndpoint(id('log')) });
    return { endpoints, environment: (options) => client.invoke(endpoints.environment, {}, options),
        arguments: (options) => client.invoke(endpoints.arguments, {}, options),
        log: (level, category, message, options) => client.invoke(endpoints.log, { level, category, message }, options) };
}
export function createOpenerClient(client, prefix) {
    const id = namespace(prefix);
    const endpoints = Object.freeze({ uri: defineEndpoint(id('uri')),
        file: defineEndpoint(id('file')), reveal: defineEndpoint(id('reveal')) });
    return { endpoints, uri: (destination, options) => client.invoke(endpoints.uri, { destination }, options),
        /** File/reveal endpoints exist only when the host supplies a filesystem scope. */
        file: (path, options) => client.invoke(endpoints.file, { path }, options),
        reveal: (path, options) => client.invoke(endpoints.reveal, { path }, options) };
}
