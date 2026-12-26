import fs from 'node:fs';

const workflow = fs.readFileSync('.github/workflows/release.yml', 'utf8');

function requireToken(token, message) {
  if (!workflow.includes(token)) throw new Error(`${message}: missing ${token}`);
}

requireToken('\n  validate:\n', 'Release workflow must define a validation gate');
requireToken('needs: prepare', 'Validation gate must use the exact release source resolved by prepare');
requireToken('uses: ./.github/workflows/runtime-integration.yml', 'Release must reuse the cross-platform runtime test workflow');
requireToken('source_ref: ${{ needs.prepare.outputs.ref }}', 'Runtime tests must target the exact release commit');
requireToken('needs: [prepare, validate, runtime, build-windows, build-linux]', 'Publishing must depend on every validation and packaging job');
requireToken("github.event_name != 'workflow_dispatch' || inputs.validate_only == false", 'Validation-only releases must not publish');
const runtime = fs.readFileSync('.github/workflows/runtime-integration.yml', 'utf8');
if (!runtime.includes('workflow_call:') ||
    !runtime.includes('os: [ubuntu-24.04, windows-latest]') ||
    !runtime.includes('ref: ${{ inputs.source_ref || github.sha }}') ||
    !runtime.includes('dotnet test tests/GameServerControl.Agent.IntegrationTests/') ||
    !runtime.includes('./scripts/test-windows-scheduled-maintenance.ps1'))
  throw new Error('Release runtime workflow must test the selected commit on both systems, including Windows scheduled maintenance.');
requireToken('node scripts/version.mjs validate-tag "$RELEASE_TAG"', 'Release gate must validate release tag SemVer independently of repository version');
requireToken('node scripts/version.mjs check', 'Release gate must validate the repository version format');
requireToken('-p:Version=${{ needs.prepare.outputs.version }}', 'Release packages must inherit their version from the release tag');
requireToken('node scripts/validate-webui.mjs', 'Release gate must validate Web UI JavaScript');
requireToken('node scripts/validate-readonly-ui.mjs', 'Release gate must validate ReadOnly UI behavior');
requireToken('node scripts/validate-global-settings.mjs', 'Release gate must validate global Settings ownership');
requireToken('node scripts/validate-mod-management.mjs', 'Release gate must validate mod/plugin management');
requireToken('dotnet run --project tools/GameServerControl.BackupCheck -c Release', 'Release gate must validate backup safety');
requireToken('dotnet run --project tools/GameServerControl.SecurityCheck -c Release', 'Release gate must validate token storage security');
requireToken('node scripts/validate-security-access.mjs', 'Release gate must validate Agent security/access contracts');
requireToken('node scripts/validate-backup-lifecycle.mjs', 'Release gate must validate backup lifecycle');
requireToken('node scripts/validate-backup-ui.mjs', 'Release gate must validate backup workspace UI');
requireToken('dotnet run --project tools/GameServerControl.ProfileCheck -c Release', 'Release gate must validate game profiles');
requireToken('npm test', 'Release gate must run Cloudflare Worker tests');
requireToken('npm run build', 'Release gate must build the Cloudflare Worker/Web UI bundle');
requireToken('wrangler deploy --dry-run', 'Release gate must dry-run the Cloudflare Worker deployment');
requireToken('cargo test --locked', 'Release gate must test the native Relay');
requireToken('cargo build --release --locked --target x86_64-unknown-linux-musl', 'Release must build the locked static native Relay');
requireToken('scripts/package-native-relay.sh publish/Relay-linux', 'Release must package native Relay and .NET fallback');
requireToken('scripts/test-native-relay-netfilter.py', 'Release must test actual firewall reconciliation and package startup');


const buildWindows = workflow.indexOf('\n  build-windows:');
const buildLinux = workflow.indexOf('\n  build-linux:');
if (buildWindows < 0 || buildLinux < 0) throw new Error('Release platform jobs are missing.');

const windowsBlock = workflow.slice(buildWindows, buildLinux);
const releaseBlockStart = workflow.indexOf('\n  release:', buildLinux);
const linuxBlock = workflow.slice(buildLinux, releaseBlockStart < 0 ? workflow.length : releaseBlockStart);

for (const [name, block] of [['build-windows', windowsBlock], ['build-linux', linuxBlock]]) {
  if (!block.includes('needs: [prepare, validate, runtime]'))
    throw new Error(`${name} must be gated by prepare + validate + runtime.`);
  if (!block.includes('./scripts/test-agent-package.ps1 -PackageDirectory'))
    throw new Error(`${name} must start and verify its actual packaged Agent before uploading artifacts.`);
}

const exactProductVersionFlag = '-p:IncludeSourceRevisionInInformationalVersion=false';
for (const project of [
  'src/GameServerControl.Agent',
  'src/GameServerControl.Runner',
  'src/GameServerControl.Tray',
  'src/GameServerControl.Relay'
]) {
  const publishMarker = `dotnet publish ${project}`;
  let offset = 0;
  let found = false;
  while ((offset = workflow.indexOf(publishMarker, offset)) >= 0) {
    found = true;
    const commandEnd = workflow.indexOf('\n\n', offset);
    const command = workflow.slice(offset, commandEnd < 0 ? workflow.length : commandEnd);
    if (!command.includes(exactProductVersionFlag))
      throw new Error(`${project} release publish must disable source revision in InformationalVersion.`);
    offset += publishMarker.length;
  }
  if (!found) throw new Error(`Release publish missing for ${project}.`);
}

for (const asset of [
  'GameServerControl-Agent-windows.zip',
  'GameServerControl-Runner-windows.zip',
  'GameServerControl-Tray-windows.zip',
  'GameServerControl-Agent-linux.tar.gz',
  'GameServerControl-Relay-linux.tar.gz',
  'GameServerControl-Install-Windows.ps1',
  'GameServerControl-Bootstrap-Windows.ps1',
  'GameServerControl-Install-Linux.sh',
  'GameServerControl-Install-Relay.sh'
]) requireToken(asset, 'Release asset contract changed unexpectedly');

if (workflow.includes('GameServerControl-Install-Cloudflare-Tunnel-Windows.ps1') ||
    workflow.includes('deploy/cloudflare/install-tunnel-windows.ps1'))
  throw new Error('Retired tunnel bootstrap must not be a release asset or checksum entry.');

// Reuse the normal Build CI gate to catch broken Cloudflare deployment controls.
await import('./validate-cloudflare-one-click.mjs');

console.log('Release validation gate contract OK.');
