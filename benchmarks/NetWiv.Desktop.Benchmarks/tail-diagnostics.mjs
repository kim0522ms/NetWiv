const tolerance = 1e-6;
function quantile(sorted, p) { return sorted[Math.ceil(sorted.length * p) - 1]; }

export function summarizeWaits(waits) {
  if (waits.length !== 4096) throw new Error('Tail diagnosis requires the unchanged 4096-chunk workload.');
  const bins = [0, 0, 0, 0], blocks = [];
  let total = 0, maximum = 0, maximumIndex = 0, tailCount = 0, longWaits = 0, run = 0, longest = 0, block = 0;
  for (let i = 0; i < waits.length; i++) {
    const value = waits[i];
    if (!Number.isFinite(value) || value < 0) throw new Error('Invalid chunk wait.');
    bins[Math.min(3, Math.floor(value + tolerance))]++;
    total += value; block += value;
    if (value > maximum) { maximum = value; maximumIndex = i; }
    if (value + tolerance >= 16) longWaits++;
    if (value + tolerance >= 2) { tailCount++; run++; longest = Math.max(longest, run); }
    else run = 0;
    if (i % 16 === 15) { blocks.push(block); block = 0; }
  }
  blocks.sort((a, b) => a - b);
  return {
    diagnostic_binary_wait_0_to_1_ms_count: bins[0],
    diagnostic_binary_wait_1_to_2_ms_count: bins[1],
    diagnostic_binary_wait_2_to_3_ms_count: bins[2],
    diagnostic_binary_wait_3_plus_ms_count: bins[3],
    diagnostic_binary_wait_ge2_count: tailCount,
    diagnostic_binary_wait_ge2_fraction: tailCount / waits.length,
    diagnostic_binary_wait_ge2_longest_run: longest,
    diagnostic_binary_wait_ge16_count: longWaits,
    diagnostic_binary_wait_first_ms: waits[0],
    diagnostic_binary_wait_total_ms: total,
    diagnostic_binary_wait_max_ms: maximum,
    diagnostic_binary_wait_max_index: maximumIndex,
    diagnostic_binary_block16_count: blocks.length,
    diagnostic_binary_block16_wait_p50_ms: quantile(blocks, .5),
    diagnostic_binary_block16_wait_p95_ms: quantile(blocks, .95),
    diagnostic_binary_block16_wait_p99_ms: quantile(blocks, .99),
    diagnostic_binary_block16_wait_max_ms: blocks.at(-1)
  };
}

export function probeTimerQuantum(now = () => performance.now()) {
  const begin = now();
  let previous = begin, elapsed = 0, calls = 1, changes = 0, minimum = Infinity, maximum = 0;
  while (calls < 100000) {
    const current = now(); calls++;
    const step = current - previous;
    if (step > 0) { changes++; minimum = Math.min(minimum, step); maximum = Math.max(maximum, step); }
    previous = current; elapsed = current - begin;
    if (elapsed >= 25) break;
  }
  return {
    diagnostic_timer_probe_calls: calls,
    diagnostic_timer_probe_positive_steps: changes,
    diagnostic_timer_probe_elapsed_ms: elapsed,
    diagnostic_timer_probe_min_positive_ms: changes ? minimum : 0,
    diagnostic_timer_probe_max_positive_ms: maximum
  };
}
