import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { readFile, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const root = fileURLToPath(new URL('..', import.meta.url));
const inventoryPath = path.join(root, 'docs/desktop-replacement-coverage.json');
const markdownPath = path.join(root, 'docs/desktop-replacement-coverage.md');
const implementations = new Set(['implemented', 'partial', 'missing', 'os-unsupported', 'retired', 'not-applicable']);
const validations = new Set(['unverified', 'blocked', 'managed', 'native-partial', 'validated']);
const acceptanceClasses = new Set(['native-ui', 'native-abi', 'managed-runtime', 'build-tooling']);
const notApplicable = new Set([
  'PACKAGE-WINDOWS/linux-x11-x64', 'PACKAGE-WINDOWS/linux-wayland-x64', 'PACKAGE-WINDOWS/macos-arm64',
  'PACKAGE-LINUX/windows-x64', 'PACKAGE-LINUX/macos-arm64',
  'PACKAGE-MACOS/windows-x64', 'PACKAGE-MACOS/linux-x11-x64', 'PACKAGE-MACOS/linux-wayland-x64',
  'PACKAGE-SIGNING/linux-x11-x64', 'PACKAGE-SIGNING/linux-wayland-x64'
]);

export async function validate(inventory, readSource) {
  assert.equal(inventory.schemaVersion, 1, 'Unsupported coverage schema');
  assert.equal(inventory.baselineRevision, 'c9ca245', 'Changing the baseline requires a deliberate inventory review');
  assert.deepEqual(inventory.platforms, ['windows-x64', 'linux-x11-x64', 'linux-wayland-x64', 'macos-arm64']);
  const unique = (values, name) => assert.equal(new Set(values).size, values.length, `Duplicate ${name}`);
  const populated = (value, name) => assert.ok(typeof value === 'string' && value.trim(), `Missing ${name}`);
  unique(inventory.features.map(feature => feature.id), 'feature ID');
  unique(inventory.gates.map(gate => gate.id), 'gate ID');
  // Fixed adopted-case IDs prevent accidental deletion from inflating the percentage.
  // A denominator revision must review this fingerprint with the fixed baseline sources.
  assert.equal(createHash('sha256').update(inventory.features.map(feature => feature.id).sort().join('\n')).digest('hex'),
    '59f6c198d55e80e9cd5ccd6acc1aedeca416ad0c620a2939a24465865ddc9fa6', 'Changed fixed baseline feature IDs; review the adopted-case denominator');
  // Acceptance intent is also fixed: moving UI cases into headless classes must not inflate validation.
  assert.equal(createHash('sha256').update(inventory.features.map(feature => `${feature.id}:${feature.acceptanceClass}`).sort().join('\n')).digest('hex'),
    '1d7c51e3366048230fa43cf3c0d8a6835f2190c11f12c4b0a6e0f35c2cfef80c', 'Changed fixed baseline acceptance classes; review native execution intent');
  const sources = new Map();
  const source = async (reference, revision) => {
    populated(reference?.path, 'source path');
    populated(reference.symbol, 'source symbol');
    assert.ok(!path.isAbsolute(reference.path) && !reference.path.split('/').includes('..') && !reference.path.includes('\\'), 'Sources must be repository-relative');
    const key = `${revision ?? 'working'}:${reference.path}`;
    if (!sources.has(key)) sources.set(key, await readSource(reference.path, revision));
    assert.ok(sources.get(key).includes(reference.symbol), `Missing source symbol ${key}#${reference.symbol}`);
  };
  for (const reference of Object.values(inventory.baselineSources)) await source(reference, inventory.baselineRevision);
  for (const reference of Object.values(inventory.replacementSources)) await source(reference);
  const gates = new Map(inventory.gates.map(gate => [gate.id, gate]));
  for (const gate of inventory.gates) {
    populated(gate.id, 'gate ID');
    assert.ok(['executable', 'missing'].includes(gate.availability), `Invalid gate availability: ${gate.id}`);
    assert.ok(['managed', 'native', 'native-library', 'static', 'acceptance'].includes(gate.kind), `Invalid gate kind: ${gate.id}`);
    await source(gate.source);
    assert.ok(gate.platforms.length && gate.platforms.every(os => inventory.platforms.includes(os)), `Invalid gate platforms: ${gate.id}`);
    if (gate.availability === 'executable') populated(gate.command, `executable command: ${gate.id}`);
    else populated(gate.reason, `missing executable gate explanation: ${gate.id}`);
  }
  for (const feature of inventory.features) {
    assert.match(feature.id, /^[A-Z][A-Z0-9-]+$/, 'Feature IDs must be stable ASCII identifiers');
    populated(feature.component, `component: ${feature.id}`);
    populated(feature.behavior, `observable behavior: ${feature.id}`);
    assert.ok(acceptanceClasses.has(feature.acceptanceClass), `Missing acceptance class: ${feature.id}`);
    assert.ok(feature.requiredModes?.length, `Missing required execution modes: ${feature.id}`);
    assert.ok(['required', 'managed-only', 'host-covered'].includes(feature.aotAvailability), `Missing AOT availability: ${feature.id}`);
    if (feature.aotAvailability !== 'required') populated(feature.notes, `AOT boundary rationale: ${feature.id}`);
    if (feature.aotAvailability === 'required') assert.ok(feature.requiredModes.includes('aot'), `Missing AOT requirement: ${feature.id}`);
    if (feature.aotAvailability === 'managed-only') assert.equal(feature.id, 'BLAZOR-MANAGED', 'Only the explicit official managed Blazor boundary can waive host AOT');
    if (feature.aotAvailability === 'host-covered') assert.equal(feature.id, 'TS-PACKAGE', 'Only the JavaScript package delegates AOT acceptance to its separately inventoried host');
    assert.ok(feature.baselineSources.length, `Missing baseline source: ${feature.id}`);
    unique(feature.baselineSources, `baseline source reference: ${feature.id}`);
    unique(feature.replacementSources, `replacement source reference: ${feature.id}`);
    unique(feature.gates, `gate reference: ${feature.id}`);
    for (const id of feature.baselineSources) assert.ok(inventory.baselineSources[id], `Missing baseline source: ${feature.id}/${id}`);
    for (const id of feature.replacementSources) assert.ok(inventory.replacementSources[id], `Missing replacement source: ${feature.id}/${id}`);
    assert.ok(feature.gates.length, `Missing required gate: ${feature.id}`);
    for (const id of feature.gates) assert.ok(gates.has(id), `Missing gate reference: ${feature.id}/${id}`);
    assert.deepEqual(Object.keys(feature.platforms), inventory.platforms, `Missing/extra platform: ${feature.id}`);
    for (const [os, assessment] of Object.entries(feature.platforms)) {
      assert.ok(implementations.has(assessment.implementation), `Invalid implementation: ${feature.id}/${os}`);
      assert.ok(validations.has(assessment.validation), `Invalid validation: ${feature.id}/${os}`);
      if (['implemented', 'partial'].includes(assessment.implementation)) assert.ok(feature.replacementSources.length, `Missing implementation source: ${feature.id}/${os}`);
      if (['os-unsupported', 'retired', 'not-applicable'].includes(assessment.implementation)) populated(feature.notes, `scope rationale: ${feature.id}/${os}`);
      if (assessment.implementation === 'not-applicable') assert.ok(feature.component === 'packaging', `Only existing platform-specific package formats/signing may leave the denominator: ${feature.id}`);
      assert.equal(assessment.implementation === 'not-applicable', notApplicable.has(`${feature.id}/${os}`), `Changed fixed baseline platform applicability: ${feature.id}/${os}`);
      if (assessment.validation === 'blocked') populated(assessment.blocker, `execution blocker: ${feature.id}/${os}`);
      if (!['unverified', 'blocked'].includes(assessment.validation)) {
        assert.ok(assessment.verificationGates?.length, `Missing verification gate: ${feature.id}/${os}`);
        for (const id of assessment.verificationGates) {
          const gate = gates.get(id);
          assert.ok(feature.gates.includes(id) && gate?.availability === 'executable' && gate.platforms.includes(os), `Invalid verification gate: ${feature.id}/${os}/${id}`);
          if (assessment.validation.startsWith('native-') || assessment.validation === 'validated') {
            assert.ok(gate.kind !== 'static' && (feature.acceptanceClass !== 'native-ui' || gate.kind === 'native') && gate.acceptanceClasses?.includes(feature.acceptanceClass), `Managed/static checks are not native acceptance for ${feature.acceptanceClass}: ${feature.id}/${os}`);
          }
          if (assessment.verifiedModes?.includes('aot')) assert.ok((gate.aot?.publish && gate.aot?.execute) || gate.aot?.publishAndExecute, `Missing AOT publish-and-execute gate: ${feature.id}/${os}`);
        }
        if (assessment.validation === 'validated') {
          assert.ok(assessment.implementation === 'implemented', `Partial implementation is not validated: ${feature.id}/${os}`);
          assert.ok(feature.requiredModes.every(mode => assessment.verifiedModes?.includes(mode)), `Missing required execution mode: ${feature.id}/${os}`);
          const availableModes = assessment.verificationGates.flatMap(id => gates.get(id).modes ?? []);
          assert.ok(assessment.verifiedModes.every(mode => availableModes.includes(mode)), `Gate does not execute claimed mode: ${feature.id}/${os}`);
        }
        if (assessment.validation.startsWith('native-') || assessment.validation === 'validated') populated(assessment.validationScope, `native observation scope: ${feature.id}/${os}`);
      }
    }
  }
}

export function totals(inventory, platform, component) {
  const applicable = inventory.features.filter(feature => (!component || feature.component === component) && feature.platforms[platform].implementation !== 'not-applicable');
  const implemented = applicable.filter(feature => feature.platforms[platform].implementation === 'implemented');
  const executed = implemented.filter(feature => feature.platforms[platform].validation === 'validated');
  const nativeUi = applicable.filter(feature => feature.acceptanceClass === 'native-ui');
  const executedUi = executed.filter(feature => feature.acceptanceClass === 'native-ui');
  return { denominator: applicable.length, implemented: implemented.length, executed: executed.length,
    partial: applicable.filter(feature => feature.platforms[platform].implementation === 'partial').length,
    missing: applicable.filter(feature => feature.platforms[platform].implementation === 'missing').length,
    unsupported: applicable.filter(feature => ['os-unsupported', 'retired'].includes(feature.platforms[platform].implementation)).length,
    nativeUiDenominator: nativeUi.length, nativeUiExecuted: executedUi.length };
}

const percentage = (count, denominator) => `${(100 * count / denominator).toFixed(1)}%`;
const short = { implemented: 'I', partial: 'P', missing: 'M', 'os-unsupported': 'U', retired: 'R', 'not-applicable': '—' };
export function render(inventory) {
  const stats = inventory.platforms.map(platform => totals(inventory, platform));
  const combined = stats.reduce((sum, row) => ({ denominator: sum.denominator + row.denominator, implemented: sum.implemented + row.implemented, executed: sum.executed + row.executed }), { denominator: 0, implemented: 0, executed: 0 });
  const lines = ['# Desktop functional replacement coverage', '',
    'Generated from [the maintained inventory](desktop-replacement-coverage.json) by `node scripts/desktop-replacement-coverage.mjs --write`. Validate with `--check`; run its integrity regressions with `node --test tests/desktop-coverage/inventory.test.mjs`.', '',
    `The fixed baseline is \`${inventory.baselineRevision}\`. The denominator contains **${inventory.features.length} adopted use cases**, not declarations, crate names or source lines. API/configuration/storage redesign is allowed. A retired behavior remains visible and receives no replacement credit. Application updates are tracked separately from this baseline. Mobile, notarization expansion and official macOS x64 are outside scope.`, '',
    '**Replacement rate** = fully implemented / applicable adopted cases. Partial/unsupported/retired cases receive zero credit. **Behavior-validation rate** = fully implemented cases whose component-appropriate target-OS execution modes passed / the same denominator. Each case declares native UI, native ABI, managed runtime or build tooling acceptance. Managed/AOT consumer execution can validate generated codecs or headless logic; fake native drivers cannot validate a native UI case. Native UI validation is also reported separately. These are maintained capability classifications, not retained per-run reports.', '',
    'Source references identify review entry points; the validator checks that they still exist. The baseline commit must be available locally (a shallow CI checkout must fetch that commit). A symbol match does not prove the behavior. Gate references describe executable checks or explicitly missing acceptance. Broad use cases require all behavior in the sentence; every partial case still needs a focused assertion review. Linux X11 and native Wayland are distinct targets; minimum macOS and physical desktop acceptance remain separate from generic native execution.', '',
    '| Target | Implemented / denominator | Replacement | Behavior validated / denominator | Validation | Native UI validated / native UI cases | Partial | Missing | Unsupported/retired |',
    '| --- | --- | --- | --- | --- | --- | --- | --- | --- |'];
  inventory.platforms.forEach((platform, index) => {
    const row = stats[index];
    lines.push(`| ${platform} | ${row.implemented}/${row.denominator} | ${percentage(row.implemented, row.denominator)} | ${row.executed}/${row.denominator} | ${percentage(row.executed, row.denominator)} | ${row.nativeUiExecuted}/${row.nativeUiDenominator} (${percentage(row.nativeUiExecuted, row.nativeUiDenominator)}) | ${row.partial} | ${row.missing} | ${row.unsupported} |`);
  });
  lines.push('', `Combined platform-case replacement: **${combined.implemented}/${combined.denominator} (${percentage(combined.implemented, combined.denominator)})**. Combined execution: **${combined.executed}/${combined.denominator} (${percentage(combined.executed, combined.denominator)})**. Minimum platform replacement: **${Math.min(...stats.map(row => 100 * row.implemented / row.denominator)).toFixed(1)}%**; minimum platform execution: **${Math.min(...stats.map(row => 100 * row.executed / row.denominator)).toFixed(1)}%**. These unweighted counts describe this fixed use-case inventory, not a percentage of every conceivable desktop feature.`, '',
    '| Component | Windows implemented / cases (validated) | X11 implemented / cases (validated) | Wayland implemented / cases (validated) | macOS implemented / cases (validated) |',
    '| --- | --- | --- | --- | --- |');
  for (const component of new Set(inventory.features.map(feature => feature.component))) {
    lines.push(`| ${component} | ${inventory.platforms.map(os => { const row = totals(inventory, os, component); return `${row.implemented}/${row.denominator} (${row.executed})`; }).join(' | ')} |`);
  }
  lines.push('',
    'Cells show implementation / validation: I = implemented, P = partial, M = missing, U = OS unsupported, R = explicitly retired; V = all required component-appropriate execution modes verified, T = tested subset without full acceptance, B = blocked, — = unverified or pre-existing format/signing not applicable. V follows the acceptance class and never turns a managed fake into native UI evidence. Unsupported Wayland behavior stays in its denominator.', '',
    '| Stable ID | Adopted behavior | Acceptance | Windows | X11 | Wayland | macOS | Gates |', '| --- | --- | --- | --- | --- | --- | --- | --- |');
  for (const feature of inventory.features) {
    const cells = inventory.platforms.map(os => {
      const assessment = feature.platforms[os];
      if (assessment.implementation === 'not-applicable') return '—';
      const validation = assessment.validation === 'validated' ? 'V' : assessment.validation === 'blocked' ? 'B' : assessment.validation === 'unverified' ? '—' : 'T';
      return `${short[assessment.implementation]} / ${validation}`;
    });
    lines.push(`| ${feature.id} | ${feature.behavior.replaceAll('|', '\\|')} | ${feature.acceptanceClass}; ${feature.requiredModes.join('+')} | ${cells.join(' | ')} | ${feature.gates.join(', ')} |`);
  }
  lines.push('', '## Missing behavior and acceptance', '',
    'These source gaps remain after the documented redesigns. IDs may be complete on another target; use the per-OS table above. `--missing` prints a sorted behavior/target/gap list; `--json` includes source references for unfinished implementation and a separate list of pending execution acceptance. No planned gate counts as a successful check.', '',
    '| Component | Partially implemented on at least one target | Missing | Unsupported / retired |', '| --- | --- | --- | --- |');
  for (const component of new Set(inventory.features.map(feature => feature.component))) {
    const rows = inventory.features.filter(feature => feature.component === component);
    const ids = states => rows.filter(feature => Object.values(feature.platforms).some(value => states.includes(value.implementation))).map(feature => feature.id).sort().join(', ') || '—';
    if (rows.some(feature => Object.values(feature.platforms).some(value => ['partial', 'missing', 'os-unsupported', 'retired'].includes(value.implementation))))
      lines.push(`| ${component} | ${ids(['partial'])} | ${ids(['missing'])} | ${ids(['os-unsupported', 'retired'])} |`);
  }
  lines.push('', 'Explicit unsupported/retired cases retain zero credit:', '');
  for (const feature of inventory.features.filter(feature => Object.values(feature.platforms).some(assessment => ['missing', 'os-unsupported', 'retired'].includes(assessment.implementation)))) {
    lines.push(`- **${feature.id}**: ${feature.behavior}${feature.notes ? ` ${feature.notes}` : ''}`);
  }
  lines.push('', '## Executable checks', '', '| Gate | Kind / target | Command |', '| --- | --- | --- |');
  for (const gate of inventory.gates.filter(gate => gate.availability === 'executable')) lines.push(`| ${gate.id} | ${gate.kind}; ${gate.platforms.join(', ')} | ${gate.environment ? `\`${JSON.stringify(gate.environment)}\` ` : ''}\`${gate.command}\` |`);
  lines.push('', 'AOT gates require `aot.publish` followed by `aot.execute` on the same target OS/backend, or an explicit `aot.publishAndExecute` consumer runner that asserts both operations. Available commands do not imply they were run. `required-*` gates deliberately identify missing executable coverage; their requirement source is design document 09. Inventory validation never executes a desktop program or upgrades a verification status.', '');
  lines.push('To update an assessment, trace the complete callable behavior and platform implementation before changing I/P/M/U/R. Upgrade V only after the named gate’s relevant assertions and every required mode execute on that target. Record the narrow observation in `validationScope`; do not add timestamps, machine inventories, retained logs or per-run reports. Intentional retirement requires a reason and remains uncredited in the fixed denominator.', '');
  return lines.join('\n');
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const inventory = JSON.parse(await readFile(inventoryPath, 'utf8'));
  const readSource = async (file, revision) => revision
    ? execFileSync('git', ['show', `${revision}:${file}`], { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true })
    : readFile(path.join(root, file), 'utf8');
  await validate(inventory, readSource);
  const markdown = render(inventory);
  if (process.argv.includes('--write')) await writeFile(markdownPath, markdown);
  else if (process.argv.includes('--check')) assert.equal(await readFile(markdownPath, 'utf8'), markdown, 'Regenerate the functional coverage Markdown');
  else if (process.argv.includes('--missing')) for (const feature of inventory.features.filter(feature => Object.values(feature.platforms).some(value => value.implementation !== 'implemented' && value.implementation !== 'not-applicable')).sort((left, right) => left.component.localeCompare(right.component) || left.id.localeCompare(right.id))) console.log(`${feature.id}\t${feature.behavior}\t${Object.entries(feature.platforms).filter(([, value]) => !['implemented', 'not-applicable'].includes(value.implementation)).map(([os, value]) => `${os}:${value.implementation}`).join(', ')}\t${feature.notes}`);
  else if (process.argv.includes('--json')) {
    console.log(JSON.stringify({ platforms: Object.fromEntries(inventory.platforms.map(os => [os, totals(inventory, os)])),
      remaining: inventory.features.filter(feature => Object.values(feature.platforms).some(value => !['implemented', 'not-applicable'].includes(value.implementation)))
        .map(feature => ({ id: feature.id, component: feature.component, behavior: feature.behavior, notes: feature.notes,
          source: feature.replacementSources.map(id => inventory.replacementSources[id]),
          platforms: feature.platforms, gates: feature.gates })),
      executionPending: inventory.features.filter(feature => Object.values(feature.platforms).some(value => value.implementation === 'implemented' && value.validation !== 'validated'))
        .map(feature => ({ id: feature.id, acceptanceClass: feature.acceptanceClass, requiredModes: feature.requiredModes,
          platforms: Object.fromEntries(Object.entries(feature.platforms).filter(([, value]) => value.implementation === 'implemented' && value.validation !== 'validated')), gates: feature.gates })) }, null, 2));
    process.exit(0);
  }
  for (const platform of inventory.platforms) {
    const row = totals(inventory, platform);
    console.log(`${platform}: replacement ${row.implemented}/${row.denominator} (${percentage(row.implemented, row.denominator)}); behavior validated ${row.executed}/${row.denominator} (${percentage(row.executed, row.denominator)}); native UI ${row.nativeUiExecuted}/${row.nativeUiDenominator}`);
  }
  console.log('PASS functional inventory integrity; this is not functional execution evidence.');
}
