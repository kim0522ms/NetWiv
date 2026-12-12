import { connectDesktopClient, defineEndpoint, defineStreamEndpoint } from '/_netwiv/desktop.js';

const client = await connectDesktopClient();
const cancellation = new AbortController();
const incoming = client.stream(defineStreamEndpoint('blazor.messages'), '', { signal: cancellation.signal, bufferSize: 8 });
const ready = await incoming.next();
if (ready.done || ready.value !== 'netwiv:blazor-ready') throw new Error('The Blazor renderer did not connect.');
let receive;
let active = true;
let sending = Promise.resolve();
let queued = 0;
const fail = error => {
  if (!active) return;
  active = false;
  cancellation.abort();
  console.error('The Blazor document disconnected.', error);
  globalThis.dispatchEvent(new CustomEvent('netwiv:blazor-error', { detail: error }));
};
const external = globalThis.external || {};
external.sendMessage = message => {
  if (!active) throw new Error('The Blazor document disconnected.');
  if (++queued > 256) { const error = new Error('The Blazor input queue is full.'); fail(error); throw error; }
  sending = sending.then(() => client.invoke(defineEndpoint('blazor.receive'), message)).finally(() => queued--);
  sending.catch(fail);
};
external.receiveMessage = callback => { receive = callback; };
Object.defineProperty(globalThis, 'external', { value: external, configurable: true });
globalThis.addEventListener('pagehide', () => { active = false; cancellation.abort(); }, { once: true });
globalThis.addEventListener('pageshow', event => { if (event.persisted) location.reload(); });
const pumping = (async () => {
  for await (const message of incoming) {
    if (!active) break;
    if (!receive) throw new Error('The Blazor JavaScript receiver is unavailable.');
    receive(message);
  }
})();
pumping.catch(fail);
const script = document.createElement('script');
script.src = '/_framework/blazor.webview.js';
script.crossOrigin = 'anonymous';
script.setAttribute('autostart', 'false');
await new Promise((resolve, reject) => { script.onload = resolve; script.onerror = reject; document.head.append(script); });
await globalThis.Blazor.start();
