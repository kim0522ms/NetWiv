import { connectDesktopClient, createDesktopClient, defineEndpoint, defineStreamEndpoint, defineBinaryEndpoint, defineUploadEndpoint,
  DesktopError, type DesktopBridge } from '@netwiv/desktop';

const endpoint = defineEndpoint<{ name: string; count: string }, { greeting: string }>('app.greet');
const client = createDesktopClient(undefined, { maxInFlight: 4 });
const result: Promise<{ greeting: string }> = client.invoke(endpoint, { name: 'World', count: '9223372036854775807' });
// @ts-expect-error Request types are enforced.
client.invoke(endpoint, { name: 5, count: '1' });
// @ts-expect-error Decimal-string request fields do not accept unsafe JS integers.
client.invoke(endpoint, { name: 'World', count: 9007199254740993 });
// @ts-expect-error Result types are preserved.
const invalidResult: Promise<{ other: number }> = result;
const abort = new AbortController();
void client.invoke(endpoint, { name: 'World', count: '1' }, { signal: abort.signal });
client.dispose();
const code: string = new DesktopError('example', 'Example').code;
declare const bridge: DesktopBridge;
createDesktopClient(bridge);
const ready: Promise<ReturnType<typeof createDesktopClient>> = connectDesktopClient({ timeoutMs: 1000,
  signal: abort.signal, maxInFlight: 2 });
void ready;
const streamEndpoint = defineStreamEndpoint<{ count: number }, string>('items');
const items: AsyncIterableIterator<string> = client.stream(streamEndpoint, { count: 5 }, { bufferSize: 2 });
const bytes: AsyncIterableIterator<Uint8Array> = client.binary(defineBinaryEndpoint<{ path: string }>('read'), { path: 'data.bin' });
// @ts-expect-error Streaming endpoints cannot be invoked as unary calls.
client.invoke(streamEndpoint, { count: 5 });
// @ts-expect-error Stream request types are enforced.
client.stream(streamEndpoint, { count: '5' });
void items; void bytes;
const upload: Promise<{ length: string }> = client.upload(defineUploadEndpoint<{ path: string }, { length: string }>('write'),
  { path: 'data.bin' }, [Uint8Array.of(1, 2)]);
// @ts-expect-error Upload sources require byte chunks, not numeric arrays.
client.upload(defineUploadEndpoint<null, number>('write'), null, [[1, 2]]);
void upload;
void code;
