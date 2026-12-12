import { execFileSync } from 'node:child_process';
import { appendFileSync, readFileSync } from 'node:fs';
import { posix as path } from 'node:path';
import { pathToFileURL } from 'node:url';

const platforms = [
  { os: 'windows-2025', rid: 'win-x64', platform: 'windows', backend: 'Windows', exe: '.exe' },
  { os: 'ubuntu-24.04', rid: 'linux-x64', platform: 'linux', backend: 'Linux', exe: '' },
  { os: 'macos-15', rid: 'osx-arm64', platform: 'macos', backend: 'MacOS', exe: '' },
];

const solution = readFileSync('NetWiv.sln', 'utf8').replaceAll('\\', '/');
const projects = [...solution.matchAll(/"((?:src|tests|samples)\/[^"]+\.csproj)"/g)].map(match => match[1]);
const directories = new Set(projects.map(file => path.dirname(file)));
const edges = [];
// Include linked source and embedded assets, even when the owning project isn't referenced.
for (const file of projects) {
  const consumer = path.dirname(file);
  for (const [, raw] of readFileSync(file, 'utf8').matchAll(/\b(?:Include|Project)=["'](\.\.[^"']+)["']/g)) {
    const source = path.join(consumer, raw.replaceAll('\\', '/'));
    edges.push({ source: source.split('*')[0], consumer });
  }
}

function affected(files, target) {
  const result = new Set();
  for (const file of files) {
    if (/\.(csproj|props|targets|sln)$/i.test(file)) return null;
    const directory = file.split('/').slice(0, 2).join('/');
    const linked = edges.filter(edge => file === edge.source || edge.source.endsWith('/') && file.startsWith(edge.source));
    for (const edge of linked) result.add(edge.consumer);
    if (directories.has(directory)) {
      if (/^src\/[^/]+\/README\.md$/.test(file)) result.add('package-readme');
      else result.add(directory);
    } else if (file.startsWith('native/netwiv-apple/')) result.add('src/NetWiv.Desktop.MacOS');
    else if (!linked.length && !/^(docs\/.+\.md|README\.md|AGENTS\.md|CONTRIBUTING\.md)$/.test(file)) return null;
  }
  for (const directory of result) {
    for (const edge of edges) {
      if (!edge.source.endsWith('.csproj') || !edge.source.startsWith(directory + '/')) continue;
      const backend = /^src\/NetWiv\.Desktop\.(Windows|Linux|MacOS)$/.exec(directory)?.[1];
      if (!backend || backend === target.backend) result.add(edge.consumer);
    }
  }
  return result;
}

export function matrix(files) {
  const include = [];
  for (const target of platforms) {
    const changed = affected(files, target);
    const windows = target.backend === 'Windows';
    const native = windows ? ['native-managed', 'native-aot'] : ['native'];
    const lanes = new Set();
    const build = [];
    if (!changed) {
      for (const lane of ['managed', ...native, 'packages', 'feed']) lanes.add(lane);
    } else for (const directory of changed) {
      const name = path.basename(directory);
      const backend = /^NetWiv\.Desktop\.(Windows|Linux|MacOS)(?:\.|$)/.exec(name)?.[1];
      if (backend && backend !== target.backend) continue;
      if (name === 'NetWiv.Toolchain.Windows.Integration.Tests' && !windows) continue;
      if (name === 'NetWiv.Desktop.Generators.Tests' && target.platform !== 'linux') continue;
      if (directory === 'package-readme') lanes.add('feed');
      else if (directory.startsWith('src/')) {
        lanes.add('feed');
        // Generated starters use SDK and runtime projects outside the test's MSBuild graph.
        if (['NetWiv.Desktop', 'NetWiv.Desktop.Assets', 'NetWiv.Desktop.Sdk', 'NetWiv.Desktop.Generators',
          'NetWiv.Toolchain', 'NetWiv.Desktop.' + target.backend].includes(name)) lanes.add('packages');
        if (name === 'NetWiv.Desktop.Sdk') {
          lanes.add('managed');
          build.push('NetWiv.Toolchain.Tests');
        }
      } else if (name === 'NetWiv.Security.Vault.Tests') lanes.add('feed');
      else if (name === 'NetWiv.Toolchain.Windows.Integration.Tests') lanes.add('packages');
      else if (backend || directory.startsWith('samples/')) {
        for (const lane of native) lanes.add(lane);
      } else {
        lanes.add('managed');
        build.push(name);
        if (name === 'NetWiv.Desktop.Services.Tests' && windows) lanes.add('native-managed');
        if (name === 'NetWiv.Toolchain.Tests') {
          lanes.add('packages');
          lanes.add('feed');
        }
      }
    }
    for (const lane of lanes) include.push({ ...target, lane, projects: lane === 'managed' ? [...new Set(build)].sort().join(',') : '' });
  }
  return { include };
}

const key = job => job.rid + ' independent runtime and package gates (' + job.lane + ')';
export function remaining(plan, history) {
  return { include: plan.include.filter(job => {
    for (const { jobs, files } of history) {
      const prior = jobs.find(item => item.name === key(job));
      if (!prior) continue;
      return prior.conclusion !== 'success' || matrix(files).include.some(item => key(item) === key(job));
    }
    return true;
  }) };
}

const git = (...args) => execFileSync('git', args, { encoding: 'utf8', maxBuffer: 16 * 1024 * 1024 });
const diff = (from, to) => git('diff', '--no-renames', '--name-only', '-z', from, to).split('\0').filter(Boolean);
const api = route => JSON.parse(execFileSync('gh', ['api', 'repos/{owner}/{repo}/actions/' + route],
  { encoding: 'utf8', timeout: 15000, stdio: ['ignore', 'pipe', 'pipe'] }));

function previous(base) {
  const env = process.env;
  if (!env.PR_NUMBER || !env.GH_TOKEN || env.GITHUB_RUN_ATTEMPT !== '1' || !/^[a-f0-9]{40}$/.test(env.PR_HEAD)) return [];
  const history = [];
  try {
    const runs = api('workflows/ci.yml/runs?event=pull_request&per_page=20&branch=' + encodeURIComponent(env.GITHUB_HEAD_REF));
    for (const run of runs.workflow_runs) {
      if (String(run.id) === env.GITHUB_RUN_ID) continue;
      const pr = run.pull_requests.find(item => String(item.number) === env.PR_NUMBER);
      if (!pr || run.head_repository?.full_name !== env.GITHUB_REPOSITORY || pr.base.sha !== base ||
          run.run_attempt !== 1 || !Number.isFinite(Date.parse(run.created_at)) ||
          run.status !== 'completed' || Date.now() - Date.parse(run.created_at) > 86400000) break;
      git('merge-base', '--is-ancestor', run.head_sha, env.PR_HEAD);
      const files = diff(run.head_sha, env.PR_HEAD);
      if (files.some(file => file.startsWith('.github/') || file.startsWith('scripts/'))) break;
      const { jobs } = api('runs/' + run.id + '/jobs?per_page=100');
      if (!jobs.some(job => job.name.includes(' independent runtime and package gates ('))) break;
      history.push({ jobs, files });
      if (history.length === 5) break;
    }
  } catch {
    console.log('Previous CI inputs could not be verified. Running all affected jobs.');
    return [];
  }
  return history;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const base = process.env.BASE_SHA;
  const files = base && /^[a-f0-9]{40}$/.test(base) && !/^0+$/.test(base) ? diff(base, 'HEAD') : [];
  const plan = matrix(files.length ? files : ['*']);
  const pending = remaining(plan, files.length ? previous(base) : []);
  console.log('Affected jobs: %d, executing: %d', plan.include.length, pending.include.length);
  appendFileSync(process.env.GITHUB_OUTPUT, 'matrix=' + JSON.stringify(pending) + '\nbuild=' + (pending.include.length > 0) + '\n');
}
