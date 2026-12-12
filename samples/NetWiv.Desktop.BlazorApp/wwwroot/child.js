void (async () => {
  while (!globalThis.__NETWIV_DESKTOP__) await new Promise(resolve => setTimeout(resolve, 20));
  const bridge = globalThis.__NETWIV_DESKTOP__;
  const request = (id, type, endpoint, args) => new Promise((resolve, reject) => {
    const unsubscribe = bridge.subscribe(message => {
      if (message.id !== id) return;
      unsubscribe();
      if (message.ok === false && message.error?.code === 'endpoint_failed') resolve();
      else reject(new Error('A child WebView accessed the primary Blazor transport.'));
    });
    bridge.postMessage(JSON.stringify({ version: 1, type, id, endpoint, args, credits: 1 }));
  });
  try {
    await request('child-invoke', 'invoke', 'blazor.receive', '__bwv:' + JSON.stringify(['AttachPage', bridge.assetBase, location.href]));
    await request('child-stream', 'stream', 'blazor.messages', '');
    bridge.postMessage(JSON.stringify({ version: 1, type: 'invoke', id: 'child-report', endpoint: 'sample.child', args: 'denied' }));
  } catch (error) {
    bridge.postMessage(JSON.stringify({ version: 1, type: 'invoke', id: 'child-failure', endpoint: 'sample.failure', args: String(error) }));
  }
})();
