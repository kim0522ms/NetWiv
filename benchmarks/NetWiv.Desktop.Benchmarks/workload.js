import {invoke, binary, creditBound} from './adapter.js';
const tailDiagnostic = new URL(import.meta.url).searchParams.has('tail-diagnostic');
const metrics = {};
const pause = ms => invoke('delay', ms);
const chunkBytes = 48 * 1024, binaryBytes = chunkBytes * 128;
function quantile(values, p) { return values[Math.max(0, Math.ceil(values.length * p) - 1)]; }
function verify(bytes) {
  for (const value of bytes) if (value !== 90) throw new Error('Binary payload corruption');
}
async function echo(name, bytes, count) {
  const payload = 'x'.repeat(bytes), durations = [];
  for (let i=0; i<50; i++) if (await invoke('echo', payload) !== payload) throw new Error('Warmup mismatch');
  await invoke('control', 'begin');
  const start = performance.now();
  for (let i=0; i<count; i++) {
    const before = performance.now();
    if (await invoke('echo', payload) !== payload) throw new Error('Echo mismatch');
    durations.push(performance.now()-before);
  }
  const elapsed = performance.now()-start;
  const allocation = await invoke('control', 'end');
  durations.sort((a,b)=>a-b);
  for (const p of [0.5,0.95,0.99]) metrics[`${name}_p${p*100}_ms`] = quantile(durations,p);
  metrics[`${name}_ops_per_sec`] = count / elapsed * 1000;
  metrics[`${name}_operations`] = count;
  metrics[`${name}_parent_allocated_bytes`] = allocation.allocated_bytes;
  metrics[`${name}_parent_allocated_bytes_per_op`] = allocation.allocated_bytes / count;
}
async function transfer(name, slow) {
  const length = slow ? binaryBytes : chunkBytes * 4096;
  const before = (await invoke('control','read')).read_bytes;
  await invoke('control','begin');
  const stream = binary(length);
  const start = performance.now();
  if (slow) {
    await pause(1000);
    const produced = (await invoke('control','read')).read_bytes-before;
    metrics.slow_paused_produced_bytes = produced;
    if (produced > chunkBytes * creditBound) throw new Error('Producer exceeded receive credit while paused');
  }
  let count=0;
  const durations=[];
  while(true) {
    const wait = performance.now(), item = await stream.next();
    const duration = performance.now()-wait;
    if(item.done) break;
    durations.push(duration);
    verify(item.value); count+=item.value.length; if(slow) await pause(10);
  }
  if(count !== length) throw new Error('Truncated binary stream');
  metrics[`${name}_mib_per_sec`] = count / 1048576 / ((performance.now()-start)/1000);
  let allocation;
  if (tailDiagnostic && !slow) {
    allocation = await invoke('control','end');
    const {summarizeWaits} = await import('./tail-diagnostics.js');
    Object.assign(metrics, summarizeWaits(durations));
  }
  durations.sort((a,b)=>a-b);
  for (const p of [0.5,0.95,0.99]) metrics[`${name}_chunk_p${p*100}_ms`] = quantile(durations,p);
  allocation ??= await invoke('control','end');
  metrics[`${name}_chunks`] = durations.length;
  metrics[`${name}_delivered_bytes`] = count;
  metrics[`${name}_parent_allocated_bytes`] = allocation.allocated_bytes;
  metrics[`${name}_parent_allocated_bytes_per_chunk`] = allocation.allocated_bytes / durations.length;
  metrics[`${name}_parent_allocated_bytes_per_mib`] = allocation.allocated_bytes / (count/1048576);
}
try {
  await invoke('control','ready');
  await invoke('control','acknowledged');
  metrics.document_visible = document.visibilityState === 'visible' ? 1 : 0;
  await invoke('control','phase:small_echo');
  await echo('small_1k',1024,1500);
  await invoke('control','phase:large_echo');
  await echo('large_256k',256*1024,100);
  await invoke('control','phase:binary');
  await transfer('binary_192m',false);
  metrics.slow_document_visible = document.visibilityState === 'visible' ? 1 : 0;
  await invoke('control','phase:slow_binary_visible_' + metrics.slow_document_visible);
  await transfer('slow_binary_6m',true);
  await invoke('control','idle');
  await invoke('control','lifecycle');
  if (tailDiagnostic) {
    const {probeTimerQuantum} = await import('./tail-diagnostics.js');
    Object.assign(metrics, probeTimerQuantum());
  }
  await invoke('complete',metrics);
} catch (error) { await invoke('failure', String(error)); }
