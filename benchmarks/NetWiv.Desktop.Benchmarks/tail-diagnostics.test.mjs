import assert from 'node:assert/strict';
import {summarizeWaits, probeTimerQuantum} from './tail-diagnostics.mjs';

const steady = summarizeWaits(Array(4096).fill(1));
assert.equal(steady.diagnostic_binary_wait_1_to_2_ms_count, 4096);
assert.equal(steady.diagnostic_binary_wait_ge2_count, 0);
assert.equal(steady.diagnostic_binary_wait_total_ms, 4096);
assert.equal(steady.diagnostic_binary_block16_count, 256);
assert.equal(steady.diagnostic_binary_block16_wait_p99_ms, 16);

const clustered = Array(4096).fill(1); clustered.fill(2, 0, 32);
const cluster = summarizeWaits(clustered);
assert.equal(cluster.diagnostic_binary_wait_ge2_count, 32);
assert.equal(cluster.diagnostic_binary_wait_ge2_longest_run, 32);
assert.equal(cluster.diagnostic_binary_wait_max_index, 0);
assert.equal(cluster.diagnostic_binary_wait_first_ms, 2);
assert.equal(cluster.diagnostic_binary_wait_ge16_count, 0);
assert.equal(cluster.diagnostic_binary_wait_total_ms, 4128);
assert.equal(cluster.diagnostic_binary_block16_wait_p99_ms, 16);
assert.equal(cluster.diagnostic_binary_block16_wait_max_ms, 32);

const alternating = Array.from({length: 4096}, (_, i) => i % 16 === 0 ? 2 : 0);
const spaced = summarizeWaits(alternating);
assert.equal(spaced.diagnostic_binary_wait_ge2_count, 256);
assert.equal(spaced.diagnostic_binary_wait_ge2_longest_run, 1);
assert.equal(spaced.diagnostic_binary_wait_total_ms, 512);
assert.equal(spaced.diagnostic_binary_block16_wait_p50_ms, 2);
assert.equal(spaced.diagnostic_binary_block16_wait_p99_ms, 2);

const boundaries = Array(4096).fill(0); boundaries.splice(0, 3, 2 - 1e-9, 1.999, 3);
const boundary = summarizeWaits(boundaries);
assert.equal(boundary.diagnostic_binary_wait_ge2_count, 2);
assert.equal(boundary.diagnostic_binary_wait_1_to_2_ms_count, 1);
assert.equal(boundary.diagnostic_binary_wait_2_to_3_ms_count, 1);
assert.equal(boundary.diagnostic_binary_wait_3_plus_ms_count, 1);
const longWaits = Array(4096).fill(0); longWaits[17] = 20; longWaits[1000] = 20;
const long = summarizeWaits(longWaits);
assert.equal(long.diagnostic_binary_wait_max_index, 17);
assert.equal(long.diagnostic_binary_wait_ge16_count, 2);
assert.equal(long.diagnostic_binary_wait_first_ms, 0);
assert.throws(() => summarizeWaits([1]), /4096/);
assert.throws(() => summarizeWaits(Array(4096).fill(NaN)), /Invalid/);
assert.throws(() => summarizeWaits(Array(4096).fill(-1)), /Invalid/);

let tick = 0;
const ticking = probeTimerQuantum(() => tick++);
assert.equal(ticking.diagnostic_timer_probe_calls, 26);
assert.equal(ticking.diagnostic_timer_probe_elapsed_ms, 25);
assert.equal(ticking.diagnostic_timer_probe_min_positive_ms, 1);
const frozen = probeTimerQuantum(() => 0);
assert.equal(frozen.diagnostic_timer_probe_calls, 100000);
assert.equal(frozen.diagnostic_timer_probe_positive_steps, 0);
assert.equal(frozen.diagnostic_timer_probe_min_positive_ms, 0);
console.log('PASS tail bins, numerical boundaries, first/maximum/long waits, clustered/spaced waits, block sums and bounded timer probe.');
