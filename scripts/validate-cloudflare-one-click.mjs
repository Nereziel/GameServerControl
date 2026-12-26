import assert from 'node:assert/strict';
import fs from 'node:fs';

// Production Cloudflare deploys must be one-click after the repository's
// non-secret Actions Variables have been configured once.
const source = fs.readFileSync('.github/workflows/cloudflare-deploy.yml', 'utf8');
const dispatchStart = source.indexOf('on:\n');
const permissionsStart = source.indexOf('\npermissions:\n', dispatchStart);
assert.ok(dispatchStart >= 0 && permissionsStart > dispatchStart, 'workflow trigger must be explicit');
const trigger = source.slice(dispatchStart, permissionsStart);
assert.match(trigger, /\n  workflow_dispatch:\s*(?:\n|$)/, 'manual dispatch must be enabled');
assert.doesNotMatch(trigger, /\binputs\s*:/, 'manual deploy must not require retyping hostnames or Access identifiers');

for (const [name, key] of [
  ['PANEL_HOSTNAME', 'GSC_CF_PANEL_HOSTNAME'],
  ['GATEWAY_ORIGIN', 'GSC_CF_GATEWAY_ORIGIN'],
  ['ACCESS_TEAM_DOMAIN', 'GSC_CF_ACCESS_TEAM_DOMAIN'],
  ['ACCESS_POLICY_AUD', 'GSC_CF_ACCESS_POLICY_AUD']
]) {
  assert.ok(source.includes(name + ': $' + '{{ vars.' + key + ' }}'),
    'non-secret ' + name + ' must come from a persistent Actions Variable ' + key);
  const start=source.indexOf('for name in ');
  const end=source.indexOf('; do',start);
  const required=start>=0&&end>start ? source.slice(start,end) : '';
  assert.ok(required.includes(name),'missing-value preflight must validate '+name);
}
assert.doesNotMatch(source, /^        env:\s*\n        run:/m,
  'removing dispatch-specific env must not leave empty YAML env mappings');
assert.doesNotMatch(source, /inputs\.(?:panel_hostname|gateway_origin|access_team_domain|access_policy_aud)/,
  'no lingering dispatch-input references');
assert.match(source, /GSC_CF_PANEL_HOSTNAME/, 'missing-variable guidance should name Variables');
for (const key of [
  'CLOUDFLARE_API_TOKEN', 'CLOUDFLARE_ACCOUNT_ID',
  'GSC_CF_HOSTS_DB_ID', 'GSC_CF_HOSTS_ENCRYPTION_KEY',
  'GSC_CF_GATEWAY_SHARED_KEY', 'GSC_CF_ACCESS_ADMIN_EMAILS'
]) {
  assert.ok(source.includes('secrets.' + key), 'Cloudflare secrets must remain in Secrets: ' + key);
}
assert.match(source, /concurrency:\s*\n[\s\S]*?cancel-in-progress:\s*false/,
  'one-click deploy must serialize production deployments');
assert.ok(source.includes('git fetch --no-tags --depth=1 origin refs/heads/main'),
  'deployment must check current main SHA, not rerun a stale source');
assert.ok(source.includes('GITHUB_REF') && source.includes('GITHUB_SHA'),
  'only main head is allowed to deploy');
const lastStaleGuard = source.lastIndexOf('git fetch --no-tags --depth=1 origin refs/heads/main');
const actualDeploy = source.indexOf('npx wrangler deploy --strict');
assert.ok(lastStaleGuard >= 0 && actualDeploy > lastStaleGuard,
  'stale reruns must be rejected before the real deployment');
console.log('Cloudflare one-click deployment contract OK.');

// Both PR and release dry-runs must use the current gateway and D1 model,
// not the old single-Agent/Tunnel credential names. All values in this file
// are public, deliberately non-production fixtures.
const config = JSON.parse(fs.readFileSync('src/GameServerControl.Cloud/wrangler.jsonc', 'utf8'));
const fixture = JSON.parse(fs.readFileSync('src/GameServerControl.Cloud/test/fixtures/ci-worker-config.json', 'utf8'));
assert.deepEqual(Object.keys(fixture).sort(), [...config.secrets.required, 'ACCESS_ADMIN_EMAILS'].sort(),
  'CI fixture must match the current Worker runtime config');
assert.ok(new URL(fixture.GATEWAY_ORIGIN).hostname.endsWith('.invalid'), 'CI gateway must be non-production');
assert.equal(Buffer.from(fixture.HOSTS_ENCRYPTION_KEY, 'base64').length, 32, 'CI key must match runtime requirements');
assert.ok(fixture.GATEWAY_SHARED_KEY.length >= 32, 'CI gateway authentication key must match runtime requirements');
for (const name of ['build.yml', 'release.yml']) {
  const workflow = fs.readFileSync('.github/workflows/' + name, 'utf8');
  assert.match(workflow, /wrangler deploy --dry-run --secrets-file test\/fixtures\/ci-worker-config\.json/,
    name + ' must use the current shared dry-run fixture');
  assert.doesNotMatch(workflow, /AGENT_ORIGIN|AGENT_(?:ADMIN|READONLY)_TOKEN|ORIGIN_ACCESS_CLIENT_(?:ID|SECRET)|install-tunnel-windows\.ps1/,
    name + ' must not retain old Tunnel CI config');
}
assert.ok(!fs.existsSync('deploy/cloudflare/install-tunnel-windows.ps1'), 'Retired installer must not remain in distribution source');
console.log('Cloudflare CI gateway config and retired installer contract OK.');
