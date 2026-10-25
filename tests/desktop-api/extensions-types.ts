import { createDesktopClient, createFileSystemClient, createFileHandleClient, createHttpClient,
  createProcessClient, createJsonStoreClient, createSharedStoreClient, createSqliteClient, createWebSocketClient,
  createFileTransferClient, createUtilityClient, createOpenerClient, ExtensionFileMode, ExtensionFileAccess,
  ExtensionSeekOrigin, ExtensionLogLevel, extensionInt64, type ExtensionFileHandle, type ExtensionSocket,
  type ExtensionHttpEvent } from '@netwiv/desktop';

const client = createDesktopClient();
const files = createFileSystemClient(client, 'host.files');
const bytes: AsyncIterableIterator<Uint8Array> = files.read('relative.bin');
void files.write('relative.bin', new Uint8Array([1]));
void files.truncate('relative.bin', 9223372036854775807n);
// @ts-expect-error There is no default namespace: it must match host registration.
createFileSystemClient(client);
// @ts-expect-error Byte input is a Uint8Array, not a base64/string guess.
files.write('relative.bin', 'AQ==');
// @ts-expect-error Int64 input does not accept a potentially lossy JS number.
files.truncate('relative.bin', 9007199254740993);
const handle: Promise<ExtensionFileHandle> = createFileHandleClient(client, 'host.handles').open('relative.bin',
  { mode: ExtensionFileMode.Open, access: ExtensionFileAccess.Read });
void handle.then(async file => { const offset: string = await file.seek(-1n, ExtensionSeekOrigin.End); void offset; await file.dispose(); });
const http: AsyncIterableIterator<ExtensionHttpEvent> = createHttpClient(client, 'host.http').send({ method: 'GET', destination: 'https://allowed.invalid/' });
void http.next().then(item => { if (!item.done && item.value.kind === 'body') { const data: Uint8Array = item.value.data; void data; } });
void createProcessClient(client, 'host.process').run('declared', ['literal']);
const store = createJsonStoreClient<{ counter: string }>(client, 'host.json');
void store.save({ counter: '9223372036854775807' });
// @ts-expect-error Store schema remains enforced.
store.save({ counter: 1 });
void createSharedStoreClient(client, 'host.shared').open('declared-alias');
void createSqliteClient(client, 'host.db').query({ sql: 'select ?', parameters: [{ kind: 'integer', integer: extensionInt64(9223372036854775807n) }] });
// @ts-expect-error SQL integers are decimal strings, never numbers.
createSqliteClient(client, 'host.db').query({ sql: 'select ?', parameters: [{ kind: 'integer', integer: 123 }] });
const socket: Promise<ExtensionSocket> = createWebSocketClient(client, 'host.sockets').connect('wss://allowed.invalid/');
void socket.then(value => value.close());
void createFileTransferClient(client, 'host.transfers').upload({ path: 'relative.bin', destination: 'https://allowed.invalid/' });
// @ts-expect-error Existing file transfer uploads require scoped paths, not guest upload byte sources.
createFileTransferClient(client, 'host.transfers').upload({ body: new Uint8Array(), destination: 'https://allowed.invalid/' });
void createUtilityClient(client, 'host.utility').log(ExtensionLogLevel.Information, 'app', 'Synthetic');
void createOpenerClient(client, 'host.opener').reveal('relative.bin');
void bytes;
