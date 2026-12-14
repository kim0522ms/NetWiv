import { DesktopError } from './index.js';
/** One reader, a fixed receive window, strict sequence and one credit per consumed item. */
export class DesktopStream {
    capacity;
    binary;
    control;
    release;
    queue = [];
    waiting;
    expected = 0n;
    ended = false;
    failure;
    removeAbort;
    constructor(capacity, binary, control, release) {
        this.capacity = capacity;
        this.binary = binary;
        this.control = control;
        this.release = release;
    }
    bind(signal) {
        if (!signal)
            return;
        const abort = () => this.cancel(new DesktopError('cancelled', 'The stream was cancelled.'));
        signal.addEventListener('abort', abort, { once: true });
        this.removeAbort = () => signal.removeEventListener('abort', abort);
        if (signal.aborted)
            abort();
    }
    [Symbol.asyncIterator]() { return this; }
    next() {
        if (this.failure)
            return Promise.reject(this.failure);
        const item = this.queue.shift();
        if (item) {
            if (!this.ended)
                this.control('credit', item.sequence);
            if (this.failure)
                return Promise.reject(this.failure);
            return Promise.resolve({ done: false, value: item.value });
        }
        if (this.ended)
            return Promise.resolve({ done: true, value: undefined });
        if (this.waiting)
            return Promise.reject(new DesktopError('busy', 'A stream supports one pending reader.'));
        return new Promise((resolve, reject) => { this.waiting = { resolve, reject }; });
    }
    async return() {
        const cancel = !this.ended;
        this.complete();
        this.queue.length = 0;
        if (cancel)
            this.control('cancel');
        return { done: true, value: undefined };
    }
    async throw(error) {
        this.cancel(error instanceof DesktopError ? error : new DesktopError('cancelled', 'The stream reader failed.'));
        throw error;
    }
    receive(message) {
        if (this.ended)
            return;
        if (message.sequence !== this.expected.toString()) {
            this.cancel(new DesktopError('protocol_error', 'The stream sequence is invalid.'));
            return;
        }
        if (message.type === 'stream-end') {
            if (message.ok === true)
                this.complete();
            else if (message.ok === false && message.error !== null && typeof message.error === 'object' &&
                typeof message.error.code === 'string' &&
                typeof message.error.message === 'string') {
                const error = message.error;
                this.fail(new DesktopError(error.code, error.message));
            }
            else
                this.cancel(new DesktopError('protocol_error', 'The stream terminal is invalid.'));
            return;
        }
        if (message.type !== 'stream-item' || this.queue.length >= this.capacity) {
            this.cancel(new DesktopError('protocol_error', 'The stream receive window was exceeded.'));
            return;
        }
        let value;
        try {
            if (this.binary) {
                const data = message.data;
                if (message.encoding === 'bytes') {
                    if (!(data instanceof Uint8Array) || !data.length || data.length > 49152)
                        throw new Error();
                    value = data;
                }
                else {
                    if (message.encoding !== 'base64' || typeof data !== 'string' || !data.length || data.length > 65536 ||
                        data.length % 4 !== 0)
                        throw new Error();
                    // Full chunks need only one scan. Padding is legal only at the end with zero unused bits.
                    const padding = data.endsWith('==') ? 2 : data.endsWith('=') ? 1 : 0;
                    const symbols = data.length - padding;
                    if (data.search(/[^A-Za-z0-9+/]/) !== (padding ? symbols : -1))
                        throw new Error();
                    if (padding) {
                        const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
                        if (alphabet.indexOf(data[symbols - 1]) & (padding === 2 ? 15 : 3))
                            throw new Error();
                    }
                    const fromBase64 = Uint8Array.fromBase64;
                    if (fromBase64)
                        value = fromBase64(data, { lastChunkHandling: 'strict' });
                    else {
                        const decoded = atob(data);
                        const bytes = new Uint8Array(decoded.length);
                        for (let index = 0; index < bytes.length; index++)
                            bytes[index] = decoded.charCodeAt(index);
                        value = bytes;
                    }
                }
            }
            else {
                const serialized = JSON.stringify(message.value);
                if (!Object.hasOwn(message, 'value') || typeof serialized !== 'string' || new TextEncoder().encode(serialized).byteLength > 262144)
                    throw new Error();
                value = message.value;
            }
        }
        catch {
            this.cancel(new DesktopError('protocol_error', 'The stream item is invalid or too large.'));
            return;
        }
        const item = { sequence: this.expected.toString(), value };
        this.expected++;
        const waiting = this.waiting;
        if (waiting) {
            this.waiting = undefined;
            this.control('credit', item.sequence);
            if (this.failure)
                waiting.reject(this.failure);
            else
                waiting.resolve({ done: false, value });
        }
        else
            this.queue.push(item);
    }
    fail(error) {
        if (this.ended)
            return;
        this.failure = error;
        this.queue.length = 0;
        this.complete();
    }
    cancel(error) {
        if (this.ended)
            return;
        this.fail(error);
        this.control('cancel');
    }
    complete() {
        if (this.ended)
            return;
        this.ended = true;
        this.removeAbort?.();
        this.removeAbort = undefined;
        this.release();
        const waiting = this.waiting;
        this.waiting = undefined;
        if (this.failure)
            waiting?.reject(this.failure);
        else
            waiting?.resolve({ done: true, value: undefined });
    }
}
