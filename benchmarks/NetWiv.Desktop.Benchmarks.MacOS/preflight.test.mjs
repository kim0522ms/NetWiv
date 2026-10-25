import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';

const source = readFileSync(new URL('./MacEntryPoint.cs', import.meta.url), 'utf8');
const match = source.match(/ForegroundAdapterSuffix = """\r?\n([\s\S]*?)\r?\n\s*""";/);
assert.ok(match, 'the maintained adapter suffix must be present');
const script = match[1].split(/\r?\n/).map(line => line.trimStart()).join('\n');
const execute = new Function('invoke', 'location', 'document', `return (async()=>{${script}})()`);
async function check(path, visibility, nativeFailure) {
  const calls = [];
  const invoke = async (endpoint, value) => {
    calls.push([endpoint, value]);
    if (endpoint === 'control' && nativeFailure) throw new Error('native foreground unavailable');
  };
  const result = execute(invoke, {pathname:path}, {visibilityState:visibility});
  if ((path === '/' || path === '/index.html') && (visibility !== 'visible' || nativeFailure)) {
    await assert.rejects(result, nativeFailure ? /native foreground unavailable/ : /must be visible/);
    assert.equal(calls[0][0], 'control');
    assert.equal(calls[0][1], 'foreground_preflight');
    assert.equal(calls[1][0], 'failure');
  } else {
    await result;
    assert.deepEqual(calls, path === '/' || path === '/index.html' ? [['control', 'foreground_preflight']] : []);
  }
}
await check('/index.html', 'visible', false);
await check('/', 'visible', false);
await check('/index.html', 'hidden', false);
await check('/index.html', 'visible', true);
await check('/shutdown.html', 'hidden', false);
await check('/quiet.html', 'hidden', false);
console.log('PASS: macOS foreground suffix rejects unavailable initial state and preserves hidden lifecycle documents');
