import assert from 'node:assert/strict';
import fs from 'node:fs';
import { needsFullChecks, selectFullChecks } from './ci-full-checks.mjs';

const fullPaths = [
  'deploy/windows/install.ps1', 'deploy/linux/gameservercontrol-agent.service',
  'scripts/test-agent-package.ps1', 'scripts/test-linux-full-installer.sh',
  '.github/workflows/build.yml', 'scripts/ci-full-checks.mjs', 'scripts/test-ci-full-checks.mjs',
  'scripts/validate-release-workflow.mjs', 'scripts/version.mjs', 'global.json',
  'Directory.Build.props', 'NuGet.Config', 'src/GameServerControl.Agent/GameServerControl.Agent.csproj',
  'src/GameServerControl.Agent/Program.cs', 'src/GameServerControl.Agent/appsettings.json',
  'src/GameServerControl.Agent/Notifications/AgentUpdateService.cs',
  'src/GameServerControl.Agent/Hyperv/WindowsRunnerServiceManager.cs',
  'src/GameServerControl.Shared/RunnerProtocol.cs', 'src/GameServerControl.Agent/Security/Example.cs',
  'src/GameServerControl.Runner/RunnerProcessHost.cs', 'src/GameServerControl.Tray/Program.cs',
];
for (const path of fullPaths) assert.equal(needsFullChecks([path]), true, path);
for (const path of ['README.md', 'src/GameServerControl.Agent/WebUi/server-workspace.js',
  'src/GameServerControl.Agent/Config/WindroseManagement.cs',
  'src/GameServerControl.Agent/Config/ZomboidManagement.cs', 'tests/ExampleTests.cs'])
  assert.equal(needsFullChecks([path]), false, path);

const base = 'a'.repeat(40), head = 'b'.repeat(40);
const git = (paths) => args => {
  if (args[0] === 'merge-base') return '';
  assert.deepEqual(args, ['diff', '--name-only', '-z', '--no-renames', base, head, '--']);
  return paths.join('\0') + '\0';
};
for (const event of ['pull_request', 'push']) {
  assert.equal(selectFullChecks(event, base, head, git(['README.md'])).full, false);
  assert.equal(selectFullChecks(event, base, head, git(['README.md', 'deploy/linux/install.sh'])).full, true);
  assert.equal(selectFullChecks(event, '0'.repeat(40), head, git([])).full, true);
  assert.equal(selectFullChecks(event, base, head, () => { throw Error('missing history'); }).full, true);
}
for (const event of ['schedule', 'workflow_dispatch', 'workflow_call']) {
  assert.equal(selectFullChecks(event, base, head, git([])).full, true);
}

const build = fs.readFileSync('.github/workflows/build.yml', 'utf8');
assert.match(build, /schedule:\s*\n\s*- cron:/);
assert.match(build, /fetch-depth: 0/);
assert.match(build, /CI_BASE_SHA: \$\{\{ github\.event\.pull_request\.base\.sha \|\| github\.event\.before \}\}/);
assert.equal((build.match(/if: needs\.scope\.outputs\.full != 'false'/g) || []).length, 4,
  'Only upgrade/soak and complete installer steps may be conditional, on both platforms.');
assert.equal((build.match(/needs: scope/g) || []).length, 2);
for (const platform of ['win-x64', 'linux-x64']) {
  const smoke = build.slice(build.indexOf(`- name: Exercise self-contained ${platform} Agent`));
  assert.match(smoke.split(/\n      - name:/)[0], /test-agent-package\.ps1 -PackageDirectory publish\/Agent-smoke/);
  assert.doesNotMatch(smoke.split(/\n      - name:/)[0], /\bif:|SoakSeconds/);
}
const release = fs.readFileSync('.github/workflows/release.yml', 'utf8');
assert.equal((release.match(/-UpgradeFromPublished -SoakSeconds 120 -AsService/g) || []).length, 2);
assert.match(release, /test-windows-full-installer\.ps1/);
assert.match(release, /test-linux-full-installer\.sh/);
assert.doesNotMatch(release, /needs\.scope\.outputs\.full/);
console.log('CI full-check classification, conservative fallback, unconditional smoke and release gates OK.');
