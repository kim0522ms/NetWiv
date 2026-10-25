import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { test } from 'node:test';
import { root, validate, totals, render } from '../../scripts/desktop-replacement-coverage.mjs';

const original = JSON.parse(await readFile(new URL('../../docs/desktop-replacement-coverage.json', import.meta.url), 'utf8'));
const allSymbols = [...Object.values(original.baselineSources), ...Object.values(original.replacementSources), ...original.gates.map(gate => gate.source)].map(source => source.symbol).join('\n');
const sources = async () => allSymbols;
const copy = () => structuredClone(original);
async function rejected(change, pattern) {
  const inventory = copy();
  change(inventory);
  await assert.rejects(validate(inventory, sources), pattern);
}

test('missing/duplicate IDs, sources and gates cannot silently shrink coverage', async () => {
  await rejected(value => value.features.push(value.features[0]), /Duplicate feature ID/);
  await rejected(value => value.gates.push(value.gates[0]), /Duplicate gate ID/);
  await rejected(value => value.features.pop(), /Changed fixed baseline feature IDs/);
  await rejected(value => value.features.find(feature => feature.id === 'IPC-EVENTS').acceptanceClass = 'managed-runtime', /Changed fixed baseline acceptance classes/);
  await rejected(value => value.features[0].baselineSources = [], /Missing baseline source/);
  await rejected(value => value.features[0].baselineSources = ['absent'], /Missing baseline source/);
  await rejected(value => value.features[0].gates = [], /Missing required gate/);
  await rejected(value => value.features[0].gates = ['absent'], /Missing gate reference/);
  await rejected(value => value.baselineSources.runtime.symbol = 'absent-symbol', /Missing source symbol/);
  await rejected(value => delete value.features[0].platforms['macos-arm64'], /Missing\/extra platform/);
  await rejected(value => value.features.find(feature => feature.id === 'PACKAGE-WINDOWS').platforms['windows-x64'].implementation = 'not-applicable', /Changed fixed baseline platform applicability/);
});

test('managed/static checks and missing AOT execution cannot earn native credit', async () => {
  await rejected(value => value.features[0].platforms['windows-x64'] = { implementation: 'implemented', validation: 'validated' }, /Missing verification gate/);
  await rejected(value => Object.assign(value.features[0].platforms['windows-x64'], { validation: 'validated', verificationGates: ['core'], verifiedModes: ['managed', 'aot'], validationScope: 'Synthetic UI' }), /not native acceptance/);
  await rejected(value => {
    const gate = value.gates.find(gate => gate.id === 'core');
    gate.acceptanceClasses = ['native-ui'];
    Object.assign(value.features[0].platforms['windows-x64'], { validation: 'validated', verificationGates: ['core'], verifiedModes: ['managed', 'aot'], validationScope: 'Relabeled fake native driver' });
  }, /not native acceptance/);
  await rejected(value => {
    Object.assign(value.features[0].platforms['windows-x64'], { validation: 'validated', verificationGates: ['windows-smoke'], verifiedModes: ['managed', 'aot'], validationScope: 'Synthetic native UI' });
    delete value.gates.find(gate => gate.id === 'windows-smoke').aot;
  }, /Missing AOT publish-and-execute/);
  await rejected(value => value.features[0].platforms['windows-x64'].implementation = 'not-applicable', /scope rationale|Only existing platform-specific/);
  await rejected(value => value.features[0].aotAvailability = 'managed-only', /AOT boundary rationale|Only the explicit official managed Blazor/);
});

test('component-appropriate headless AOT earns behavior credit without UI credit', async () => {
  const inventory = copy();
  for (const feature of inventory.features) for (const assessment of Object.values(feature.platforms)) assessment.validation = 'unverified';
  const feature = inventory.features.find(feature => feature.id === 'APP-STATE');
  Object.assign(feature.platforms['windows-x64'], { implementation: 'implemented', validation: 'validated',
    verificationGates: ['extensions-windows'], verifiedModes: ['managed', 'aot'], validationScope: 'Headless actual service ownership' });
  await validate(inventory, sources);
  assert.equal(totals(inventory, 'windows-x64').executed, 1);
  assert.equal(totals(inventory, 'windows-x64').nativeUiExecuted, 0);
  assert.equal(totals(inventory, 'linux-x11-x64').executed, 0);
  const gate = inventory.gates.find(gate => gate.id === 'extensions-windows');
  gate.aot = { publishAndExecute: 'Run a source-backed consumer runner that publishes and executes AOT' };
  await validate(inventory, sources);
  await rejected(value => {
    const row = value.features.find(feature => feature.id === 'APP-STATE');
    row.platforms['windows-x64'].verifiedModes = ['managed'];
  }, /Missing required execution mode/);
});

test('unsupported and partial stay in denominator; Windows execution does not transfer', async () => {
  const inventory = copy();
  for (const feature of inventory.features) for (const assessment of Object.values(feature.platforms)) Object.assign(assessment, { implementation: 'partial', validation: 'unverified' });
  const feature = inventory.features[0];
  Object.assign(feature.platforms['windows-x64'], { implementation: 'implemented', validation: 'validated' });
  feature.platforms['linux-wayland-x64'].implementation = 'os-unsupported';
  const windows = totals(inventory, 'windows-x64');
  assert.equal(windows.denominator, inventory.features.length);
  assert.equal(windows.implemented, 1);
  assert.equal(windows.executed, 1);
  assert.equal(totals(inventory, 'linux-wayland-x64').denominator, inventory.features.length);
  assert.equal(totals(inventory, 'macos-arm64').executed, 0);
  assert.match(render(inventory), /minimum platform execution: \*\*0\.0%/);
  assert.ok(root);
});
