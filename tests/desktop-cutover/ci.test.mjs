import assert from 'node:assert/strict';
import test from 'node:test';
import { matrix, remaining } from '../../scripts/desktop-ci.mjs';

test('documentation changes keep static checks and packaged README changes also validate feeds', () => {
  assert.deepEqual(matrix(['README.md', 'docs/api-status.md']).include, []);
  const packages = matrix(['docs/api-status.md', 'src/NetWiv.Desktop.Blazor/README.md']).include;
  assert.deepEqual(packages.map(job => job.lane), ['feed', 'feed', 'feed']);
});

test('platform smoke changes combine without skipping shared changes', () => {
  const linux = 'tests/NetWiv.Desktop.Linux.Smoke/HistoryChecks.cs';
  const windows = 'tests/NetWiv.Desktop.Windows.Smoke/InputSmoke.cs';
  const jobs = matrix([linux, windows, linux]).include;
  assert.deepEqual(jobs.filter(job => job.backend === 'Linux').map(job => job.lane), ['native']);
  assert.deepEqual(jobs.filter(job => job.backend === 'Windows').map(job => job.lane), ['native-managed', 'native-aot']);
  assert.equal(jobs.length, 3);
  for (const file of ['Directory.Build.props', 'src/NetWiv.Desktop/Session.cs', '.github/workflows/ci.yml', '*']) {
    const full = matrix([linux, file]).include;
    assert.equal(full.length, 13);
    for (const lane of ['managed', 'packages', 'feed']) {
      assert.equal(new Set(full.filter(job => job.lane === lane).map(job => job.rid)).size, 3);
    }
  }
});

test('linked sources, embedded guides and generated consumers propagate to their owners', () => {
  const linked = matrix(['tests/NetWiv.Desktop.Generators.Numeric.Consumer/PresetWireCases.cs']).include;
  assert.equal(linked.length, 3);
  for (const job of linked) {
    assert.equal(job.projects, 'NetWiv.Desktop.Generators.Consumer,NetWiv.Desktop.Generators.Numeric.Consumer');
  }
  for (const file of ['docs/desktop-toolchain.md', 'src/NetWiv.Desktop.Bindings/README.md',
    'src/NetWiv.Desktop.Sdk/buildTransitive/NetWiv.Desktop.Sdk.targets']) {
    const jobs = matrix([file]).include;
    for (const lane of ['managed', 'packages', 'feed']) assert.equal(jobs.filter(job => job.lane === lane).length, 3);
  }
  const windows = matrix(['src/NetWiv.Desktop.Windows/Window.cs']).include;
  assert.equal(windows.length, 4);
  assert.ok(windows.every(job => job.backend === 'Windows'));
  assert.deepEqual(matrix(['tests/NetWiv.Desktop.Generators.Tests/GeneratorTests.cs']).include.map(job => job.rid), ['linux-x64']);
});

test('the most recent result for each job must succeed and its inputs must still match', () => {
  const plan = matrix(['*']);
  const jobs = plan.include.map(job => ({
    name: job.rid + ' independent runtime and package gates (' + job.lane + ')', conclusion: 'success',
  }));
  const linux = ['tests/NetWiv.Desktop.Linux.Smoke/HistoryChecks.cs'];
  const prior = { jobs, files: linux };
  assert.deepEqual(remaining(plan, [prior]), matrix(linux));
  assert.deepEqual(remaining(plan, [{ jobs, files: ['README.md'] }]), { include: [] });
  assert.deepEqual(remaining(plan, [{ jobs, files: ['Directory.Build.targets'] }]), plan);
  assert.deepEqual(remaining(plan, []), plan);
  for (const conclusion of ['failure', 'cancelled', 'skipped', null]) {
    const latest = { jobs: [{ ...jobs[0], conclusion }], files: [] };
    assert.deepEqual(remaining(plan, [latest, prior]).include, [plan.include[0], ...matrix(linux).include]);
  }
});
