import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import { pathToFileURL } from 'node:url';

// Conservative: packaging, installation, service lifecycle, security and build
// inputs always get native upgrade/rollback tests. Ordinary gameplay/UI changes
// still get cross-platform build, integration tests and a packaged smoke test.
export function needsFullChecks(paths) {
  return paths.some(path =>
    /^(?:deploy|\.github)\//i.test(path) ||
    /^scripts\/(?:ci-full-checks|test-ci-full-checks|validate-release-workflow|version)\.mjs$/i.test(path) ||
    /\.(?:ps1|sh|bash|service|csproj|slnx?|props|targets)$/i.test(path) ||
    /(?:^|\/)(?:global\.json|nuget\.config|packages\.lock\.json|Directory\.Build\.rsp)$/i.test(path) ||
    /^src\/GameServerControl\.(?:Runner|Tray)\//i.test(path) ||
    /^src\/GameServerControl\.Agent\/(?:Program\.cs$|(?:appsettings|servers).*\.json$|(?:Auth|Security|Hyperv)\/|Notifications\/(?:AgentUpdateService|UpdateChecker)\.cs$|Config\/AgentSettingsEndpoints\.cs$)/i.test(path) ||
    /^src\/GameServerControl\.Shared\/(?:RunnerProtocol|SecretFilePermissions|WindowsUpdaterPathSecurity)\.cs$/i.test(path)
  );
}

export function selectFullChecks(event, base, head, git = (args) => execFileSync('git', args, { encoding: 'utf8' })) {
  if (!['pull_request', 'push'].includes(event)) return { full: true, reason: 'scheduled, manual or other non-incremental run' };
  const sha = /^[a-f0-9]{40}$/i;
  if (!sha.test(base ?? '') || !sha.test(head ?? '') || /^0+$/.test(base)) return { full: true, reason: 'missing or invalid comparison commit' };
  try {
    // PR checkout is the synthetic merge commit. Reject missing/non-ancestor
    // history (including force pushes) rather than silently skipping coverage.
    git(['merge-base', '--is-ancestor', base, head]);
    const paths = git(['diff', '--name-only', '-z', '--no-renames', base, head, '--']).split('\0').filter(Boolean);
    const full = needsFullChecks(paths);
    return { full, reason: full ? 'packaging, CI, service or security change' : 'ordinary source or documentation change' };
  } catch {
    return { full: true, reason: 'could not safely determine changed paths' };
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const result = selectFullChecks(process.env.CI_EVENT_NAME, process.env.CI_BASE_SHA, process.env.CI_HEAD_SHA);
  console.log(`Full package checks: ${result.full} (${result.reason})`);
  if (!process.env.GITHUB_OUTPUT) throw new Error('GITHUB_OUTPUT is missing.');
  fs.appendFileSync(process.env.GITHUB_OUTPUT, `full=${result.full}\n`);
}
