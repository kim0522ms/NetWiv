import { DesktopError } from './index.js';
/** Pulls at most one source item and sends one bounded chunk per native consumption credit. */
export class DesktopUpload {
    source;
    send;
    release;
    result;
    resolve;
    reject;
    iterator;
    current;
    offset = 0;
    sequence = 0n;
    awaiting;
    ready = false;
    ended = false;
    terminal = false;
    pulling = false;
    removeAbort;
    constructor(source, send, release) {
        this.source = source;
        this.send = send;
        this.release = release;
        this.result = new Promise((resolve, reject) => { this.resolve = resolve; this.reject = reject; });
    }
    bind(signal) {
        if (!signal)
            return;
        const abort = () => this.cancel(new DesktopError('cancelled', 'The upload was cancelled.'));
        signal.addEventListener('abort', abort, { once: true });
        this.removeAbort = () => signal.removeEventListener('abort', abort);
        if (signal.aborted)
            abort();
    }
    receive(message) {
        if (this.terminal)
            return;
        if (message.type === 'upload-ready') {
            if (this.ready || message.credits !== 1) {
                this.cancel(new DesktopError('protocol_error', 'The upload admission is invalid.'));
                return;
            }
            this.ready = true;
        }
        else if (message.type === 'upload-credit') {
            if (!this.ready || this.awaiting === undefined || message.sequence !== this.awaiting) {
                this.cancel(new DesktopError('protocol_error', 'The upload credit sequence is invalid.'));
                return;
            }
            this.awaiting = undefined;
        }
        else if (message.type === 'result') {
            if (message.ok === true && Object.hasOwn(message, 'value')) {
                this.complete();
                this.resolve(message.value);
            }
            else if (message.ok === false && message.error !== null && typeof message.error === 'object' &&
                typeof message.error.code === 'string' && typeof message.error.message === 'string') {
                const error = message.error;
                this.fail(new DesktopError(error.code, error.message));
            }
            else
                this.cancel(new DesktopError('protocol_error', 'The upload result is invalid.'));
            return;
        }
        else
            return;
        void this.pump();
    }
    /** Response completion releases the input even when its producer is still awaiting next(). */
    finishInput() {
        if (this.terminal)
            return;
        this.complete();
        this.resolve();
    }
    fail(error) {
        if (this.terminal)
            return;
        this.complete();
        this.reject(error);
    }
    cancel(error) {
        if (this.terminal)
            return;
        this.fail(error);
        this.send('cancel');
    }
    complete() {
        this.terminal = true;
        this.current = undefined;
        this.removeAbort?.();
        this.removeAbort = undefined;
        this.release();
        // A noncooperative source cannot delay native terminal completion or send late data.
        try {
            Promise.resolve(this.iterator?.return?.()).catch(() => { });
        }
        catch { /* Source cleanup is best effort. */ }
    }
    async pump() {
        if (this.pulling || this.terminal || this.ended || !this.ready || this.awaiting !== undefined)
            return;
        this.pulling = true;
        try {
            if (!this.iterator) {
                if (this.source instanceof ArrayBuffer)
                    this.iterator = [new Uint8Array(this.source)][Symbol.iterator]();
                else if (this.source instanceof Uint8Array)
                    this.iterator = [this.source][Symbol.iterator]();
                else {
                    const asynchronous = this.source[Symbol.asyncIterator];
                    this.iterator = typeof asynchronous === 'function' ? asynchronous.call(this.source)
                        : this.source[Symbol.iterator]();
                }
            }
            if (!this.current || this.offset === this.current.byteLength) {
                const item = await this.iterator.next();
                if (this.terminal)
                    return;
                if (item.done) {
                    this.ended = true;
                    this.current = undefined;
                    this.send('upload-end', { sequence: this.sequence.toString() });
                    return;
                }
                if (!(item.value instanceof Uint8Array) || item.value.byteLength === 0) {
                    throw new DesktopError('invalid_args', 'Upload source items must be nonempty Uint8Array values.');
                }
                this.current = item.value;
                this.offset = 0;
            }
            const chunk = this.current.subarray(this.offset, this.offset + 49152);
            const data = btoa(String.fromCharCode(...chunk));
            this.awaiting = this.sequence.toString();
            this.sequence++;
            this.offset += chunk.byteLength;
            this.send('upload-item', { sequence: this.awaiting, encoding: 'base64', data });
        }
        catch (error) {
            this.cancel(error instanceof DesktopError ? error : new DesktopError('upload_source_failed', 'The upload source failed.'));
        }
        finally {
            this.pulling = false;
            // A synchronous test/custom transport may acknowledge during send().
            if (!this.terminal && !this.ended && this.awaiting === undefined)
                queueMicrotask(() => void this.pump());
        }
    }
}
