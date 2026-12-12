const reportFailure = async error => {
  const end = Date.now() + 10000;
  while (!globalThis.__NETWIV_DESKTOP__ && Date.now() < end) await new Promise(resolve => setTimeout(resolve, 20));
  globalThis.__NETWIV_DESKTOP__?.postMessage(JSON.stringify({ type: 'invoke', version: 1, id: 'sample-failure', endpoint: 'sample.failure', args: String(error) }));
};
globalThis.addEventListener('error', event => { void reportFailure((event.message || 'Browser script failed.') + ' at ' + event.filename + ':' + event.lineno + ' ' + (event.error?.message || '')); });
globalThis.addEventListener('unhandledrejection', event => { void reportFailure(event.reason); });
globalThis.addEventListener('netwiv:blazor-error', event => { void reportFailure(event.detail); });
globalThis.netwivDemo = {
  echo: value => 'JavaScript received: ' + value,
  never: () => { document.body.dataset.pending = 'true'; return new Promise(() => {}); },
  runSmoke: callback => {
    // Start independently so the .NET OnAfterRender callback can finish before event dispatch.
    void (async () => {
      const wait = async predicate => {
        const end = Date.now() + 10000;
        while (!predicate()) {
          if (Date.now() > end) throw new Error('DOM update timed out');
          await new Promise(resolve => setTimeout(resolve, 20));
        }
      };
      const second = location.pathname === '/second';
      try {
        await wait(() => document.querySelector('#interop')?.textContent === 'JavaScript received: Hello from .NET');
        const input = document.querySelector('#name');
        input.value = 'Blazor';
        input.dispatchEvent(new Event('change', { bubbles: true }));
        document.querySelector('#increment').click();
        await wait(() => document.querySelector('#result')?.textContent === 'Blazor: 1');
        if (!second) {
          document.querySelector('#route').click();
          await wait(() => document.querySelector('#location')?.textContent.endsWith('/nested/route'));
          document.querySelector('#pending').click();
          await wait(() => document.body.dataset.pending === 'true');
        }
        await callback.invokeMethodAsync('Complete', second ? 'second' : 'first');
      } catch (error) { await callback.invokeMethodAsync('Complete', String(error)); }
    })();
  }
};
