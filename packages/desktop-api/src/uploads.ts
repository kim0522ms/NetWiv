import { DesktopError } from './index.js';

export type UploadSource = AsyncIterable<Uint8Array> | Iterable<Uint8Array> | Uint8Array | ArrayBuffer;

/** Pulls at most one source item and sends one bounded chunk per native consumption credit. */
export class DesktopUpload<T> {
  readonly result: Promise<T>;
  private resolve!: (value: T) => void;
  private reject!: (error: DesktopError) => void;
  private iterator: AsyncIterator<Uint8Array> | Iterator<Uint8Array> | undefined;
  private current: Uint8Array | undefined;
  private offset = 0;
  private sequence = 0n;
  private awaiting: string | undefined;
  private ready = false;
  private ended = false;
  private terminal = false;
  private pulling = false;
  private removeAbort: (() => void) | undefined;

  constructor(private readonly source: UploadSource,
    private readonly send: (type: 'upload-item' | 'upload-end' | 'cancel', fields?: Record<string, unknown>) => void,
    private readonly release: () => void) {
    this.result = new Promise((resolve, reject) => { this.resolve = resolve; this.reject = reject; });
  }

  bind(signal?: AbortSignal): void {
    if (!signal) return;
    const abort = () => this.cancel(new DesktopError('cancelled', 'The upload was cancelled.'));
    signal.addEventListener('abort', abort, { once: true });
    this.removeAbort = () => signal.removeEventListener('abort', abort);
    if (signal.aborted) abort();
  }

  receive(message: Record<string, unknown>): void {
    if (this.terminal) return;
    if (message.type === 'upload-ready') {
      if (this.ready || message.credits !== 1) { this.cancel(new DesktopError('protocol_error', 'The upload admission is invalid.')); return; }
      this.ready = true;
    } else if (message.type === 'upload-credit') {
      if (!this.ready || this.awaiting === undefined || message.sequence !== this.awaiting) {
        this.cancel(new DesktopError('protocol_error', 'The upload credit sequence is invalid.')); return;
      }
      this.awaiting = undefined;
    } else if (message.type === 'result') {
      if (message.ok === true && Object.hasOwn(message, 'value')) { this.complete(); this.resolve(message.value as T); }
      else if (message.ok === false && message.error !== null && typeof message.error === 'object' &&
          typeof (message.error as Record<string, unknown>).code === 'string' && typeof (message.error as Record<string, unknown>).message === 'string') {
        const error = message.error as { code: string; message: string };
        this.fail(new DesktopError(error.code, error.message));
      } else this.cancel(new DesktopError('protocol_error', 'The upload result is invalid.'));
      return;
    } else return;
    void this.pump();
  }

  /** Response completion releases the input even when its producer is still awaiting next(). */
  finishInput(this: DesktopUpload<void>): void {
    if (this.terminal) return;
    this.complete();
    this.resolve();
  }

  fail(error: DesktopError): void {
    if (this.terminal) return;
    this.complete();
    this.reject(error);
  }

  private cancel(error: DesktopError): void {
    if (this.terminal) return;
    this.fail(error);
    this.send('cancel');
  }

  private complete(): void {
    this.terminal = true;
    this.current = undefined;
    this.removeAbort?.(); this.removeAbort = undefined;
    this.release();
    // A noncooperative source cannot delay native terminal completion or send late data.
    try { Promise.resolve(this.iterator?.return?.()).catch(() => {}); } catch { /* Source cleanup is best effort. */ }
  }

  private async pump(): Promise<void> {
    if (this.pulling || this.terminal || this.ended || !this.ready || this.awaiting !== undefined) return;
    this.pulling = true;
    try {
      if (!this.iterator) {
        if (this.source instanceof ArrayBuffer) this.iterator = [new Uint8Array(this.source)][Symbol.iterator]();
        else if (this.source instanceof Uint8Array) this.iterator = [this.source][Symbol.iterator]();
        else {
          const asynchronous = (this.source as AsyncIterable<Uint8Array>)[Symbol.asyncIterator];
          this.iterator = typeof asynchronous === 'function' ? asynchronous.call(this.source)
            : (this.source as Iterable<Uint8Array>)[Symbol.iterator]();
        }
      }
      if (!this.current || this.offset === this.current.byteLength) {
        const item = await this.iterator.next();
        if (this.terminal) return;
        if (item.done) {
          this.ended = true;
          this.current = undefined;
          this.send('upload-end', { sequence: this.sequence.toString() });
          return;
        }
        if (!(item.value instanceof Uint8Array) || item.value.byteLength === 0) {
          throw new DesktopError('invalid_args', 'Upload source items must be nonempty Uint8Array values.');
        }
        this.current = item.value; this.offset = 0;
      }
      const chunk = this.current.subarray(this.offset, this.offset + 49152);
      const data = btoa(String.fromCharCode(...chunk));
      this.awaiting = this.sequence.toString(); this.sequence++;
      this.offset += chunk.byteLength;
      this.send('upload-item', { sequence: this.awaiting, encoding: 'base64', data });
    } catch (error) {
      this.cancel(error instanceof DesktopError ? error : new DesktopError('upload_source_failed', 'The upload source failed.'));
    } finally {
      this.pulling = false;
      // A synchronous test/custom transport may acknowledge during send().
      if (!this.terminal && !this.ended && this.awaiting === undefined) queueMicrotask(() => void this.pump());
    }
  }
}
