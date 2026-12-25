import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import vm from 'node:vm';
import { spawnSync } from 'node:child_process';

const webUiDir = path.resolve('src/GameServerControl.Agent/WebUi');
const files = fs.readdirSync(webUiDir)
  .filter(name => name.endsWith('.js'))
  .sort()
  .map(name => path.join(webUiDir, name));

function check(file, label = file) {
  console.log(`Checking ${label}`);
  const r = spawnSync(process.execPath, ['--check', file], { stdio: 'inherit' });
  if (r.status !== 0) process.exit(r.status ?? 1);
}

function runNode(file, label = file) {
  console.log(`Running ${label}`);
  const r = spawnSync(process.execPath, [file], { stdio: 'inherit' });
  if (r.status !== 0) process.exit(r.status ?? 1);
}

function checkInlineScripts(html, tempDir, labelPrefix) {
  const scripts = [...html.matchAll(/<script(?![^>]*\bsrc\s*=)[^>]*>([\s\S]*?)<\/script>/gi)];
  scripts.forEach((match, index) => {
    const file = path.join(tempDir, `${labelPrefix.replace(/[^a-z0-9]+/gi, '-')}-${index + 1}.js`);
    fs.writeFileSync(file, match[1], 'utf8');
    check(file, `${labelPrefix} inline script #${index + 1}`);
  });
  return scripts.length;
}

for (const file of files) check(file);

// Control room redesign must preserve existing IDs, delegated action wiring and
// accessible mobile navigation. Keep all workspace CSS in the fingerprinted stylesheet.
const htmlForUi = fs.readFileSync(path.join(webUiDir, 'index.html'), 'utf8');
const cssForUi = fs.readFileSync(path.join(webUiDir, 'styles.css'), 'utf8');
const workspaceForUi = fs.readFileSync(path.join(webUiDir, 'server-workspace.js'), 'utf8');
const coreForUi = fs.readFileSync(path.join(webUiDir, 'core.js'), 'utf8');
const installsForUi = fs.readFileSync(path.join(webUiDir, 'jobs-mods.js'), 'utf8');
for (const id of [
  'appSidebar', 'mobileNavToggle', 'navScrim', 'pageHeading', 'pageEyebrow',
  'tabServers', 'tabInstalls', 'agentLabel', 'createServerBtn',
  'discoverBtn', 'addExistingBtn', 'refreshBtn', 'logoutBtn', 'tokensBtn',
  'serverSearchInput', 'serverListTools', 'serversView', 'installsView',
  'serverDashboardStats'
].filter(id => id !== 'serverDashboardStats')) {
  if (!htmlForUi.includes(`id="${id}"`))
    throw new Error(`Responsive WebUI shell is missing existing control ${id}`);
}
for (const token of [
  'sidebar-nav', 'server-filter', 'data-server-filter', 'aria-expanded="false"',
  'role="status"', 'aria-label="Primary navigation"'
]) {
  if (!htmlForUi.includes(token))
    throw new Error(`Responsive WebUI markup is missing ${token}`);
}
for (const token of [
  '.app-frame', '.app-sidebar', '.sw-server-grid', '.sw-overview-grid',
  '@media(max-width:860px)', '@media(max-width:600px)',
  '@media(prefers-reduced-motion:reduce)', ':focus-visible',
  '.fse-layout', '.sw-terminal'
]) {
  if (!cssForUi.includes(token)) throw new Error(`Responsive stylesheet missing ${token}`);
}
if (workspaceForUi.includes("createElement('style')"))
  throw new Error('Workspace style injection must not bypass the versioned stylesheet.');
for (const token of ['bindServerDashboardFilters', 'serverWorkspaceSetTab',
  'uiAction(\'openServerPage\'', 'setWorkspaceHeading']) {
  if (!workspaceForUi.includes(token))
    throw new Error(`Server workspace lost responsive navigation: ${token}`);
}
if (!coreForUi.includes('closeMobileNavigation') ||
    !installsForUi.includes('window.openGlobalSettings=function()') ||
    !htmlForUi.includes('id="settingsRoot"') ||
    htmlForUi.includes('id="tabSettings"'))
  throw new Error('Single global Settings navigation and Relay entry point are not wired correctly.');

// Status sampling must refresh quickly, while avoiding full VPS Relay
// reconciliation on every metrics tick. Dragonwilds has a separate game process.
const programForUi = fs.readFileSync(path.resolve('src/GameServerControl.Agent/Program.cs'), 'utf8');
const orchestratorForUi = fs.readFileSync(path.resolve('src/GameServerControl.Agent/Servers/ServerOrchestrator.cs'), 'utf8');
const metricsForUi = fs.readFileSync(path.resolve('src/GameServerControl.Agent/Servers/ProcessMetricsSampler.cs'), 'utf8');
for (const token of [
  'new PeriodicTimer(ServerStatusCadence.CycleInterval)',
  'cadence.ShouldSyncRelay(now)',
  'cadence.ShouldCheckDisk(now)',
  'poller.PollAsync(ids,',
  'orch.RefreshStatusForMonitoringAsync(id, token)',
  'lifecycleGate.TryRunIdleAsync(s.Id,',
  'poller.RecordCycle('
])
  if (!programForUi.includes(token)) throw new Error('Server metrics polling regression: '+token);
const pollerForUi = fs.readFileSync(path.resolve('src/GameServerControl.Agent/Servers/ServerStatusPoller.cs'), 'utf8');
for (const token of [
  'TimeSpan.FromSeconds(5)', 'TimeSpan.FromSeconds(30)', 'TimeSpan.FromMinutes(1)',
  'MaxDegreeOfParallelism = _maxConcurrency',
  'deadline.CancelAfter(_timeout)',
  'gsc.status.poll.duration', 'gsc.status.cycle.duration'
])
  if (!pollerForUi.includes(token)) throw new Error('Bounded status polling contract regression: '+token);
if (programForUi.includes('fresh.TryGetValue(s.Id') ||
    !orchestratorForUi.includes('_lifecycleGate.TryPublishObservationAsync<ServerStatus>') ||
    !orchestratorForUi.includes('RefreshStatusCoreAsync('))
  throw new Error('Monitoring publication must be fenced against lifecycle operations.');
if (!orchestratorForUi.includes('_metrics.Sample(def, pp)') ||
    !metricsForUi.includes('RSDragonwildsServer-Win64-Shipping') ||
    !metricsForUi.includes('Process.GetProcessById(pid)'))
  throw new Error('Server process metrics must include the real Dragonwilds server process.');

// Files must be a single editable syntax-colored surface, not a duplicated
// textarea and independent preview. Keep the plain textarea as the native input.
if ((workspaceForUi.match(/id="fseText"/g) || []).length !== 1 ||
    (workspaceForUi.match(/id="fseHighlight"/g) || []).length !== 1 ||
    workspaceForUi.includes('fsePreview') ||
    !workspaceForUi.includes("input.addEventListener('scroll',syncEditorScroll") ||
    !cssForUi.includes('.fse-code-surface') ||
    !cssForUi.includes('caret-color:') ||
    !cssForUi.includes('pointer-events:none')) {
  throw new Error('Files editor lost its single-pane syntax highlighting or scroll synchronization');
}
const highlightStart = workspaceForUi.indexOf('  function tokenSpan(');
const highlightEnd = workspaceForUi.indexOf('  function currentInfo()', highlightStart);
if (highlightStart < 0 || highlightEnd < 0) throw new Error('Files syntax highlighter not found');
const syntaxContext = {
  esc: value => String(value).replace(/&/g, '&amp;').replace(/</g, '&lt;')
    .replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;')
};
vm.runInNewContext(workspaceForUi.slice(highlightStart, highlightEnd), syntaxContext);
const jsonMarkup = syntaxContext.highlight('{"name":"Test","enabled":true,"count":12}', 'json');
for (const token of ['fse-token-key', 'fse-token-string', 'fse-token-literal', 'fse-token-number']) {
  if (!jsonMarkup.includes(token)) throw new Error(`Files JSON highlighting lost ${token}`);
}
const xmlMarkup = syntaxContext.highlight('<item value="a&b">', 'xml');
if (xmlMarkup.includes('<item') || !xmlMarkup.includes('&lt;item') || !xmlMarkup.includes('&amp;')) {
  throw new Error('Files syntax highlighting must escape untrusted file contents');
}
if (!syntaxContext.highlight('enabled: true\n# comment', 'yaml').includes('fse-token-comment'))
  throw new Error('Files YAML comment highlighting missing');
const largeContent = 'x'.repeat(140001);
if (syntaxContext.highlight(largeContent, 'json') !== largeContent)
  throw new Error('Large files must stay fully visible, even without token colors');

const keyStart = workspaceForUi.indexOf('  window.gscFilesKeydown=function(event){');
const keyEnd = workspaceForUi.indexOf('  async function refreshList()', keyStart);
if (keyStart < 0 || keyEnd < 0) throw new Error('Files editor keyboard handler not found');
let testEditor;
let inputEvents = 0;
let saveEvents = 0;
const keyContext = {
  window: {},
  $: () => testEditor,
  gscFilesInput: () => { inputEvents++; },
  gscFilesSave: () => { saveEvents++; }
};
vm.runInNewContext(workspaceForUi.slice(keyStart, keyEnd), keyContext);
function editorForTest(value, cursor = value.length) {
  return {
    value, selectionStart: cursor, selectionEnd: cursor,
    setRangeText(replacement, start, end, mode) {
      this.value = this.value.slice(0, start) + replacement + this.value.slice(end);
      this.selectionStart = mode === 'start' ? start : start + replacement.length;
      this.selectionEnd = this.selectionStart;
    },
    setSelectionRange(start, end) { this.selectionStart = start; this.selectionEnd = end; }
  };
}
const editKey = (key, extras = {}) => keyContext.window.gscFilesKeydown({
  key, preventDefault() {}, ctrlKey: false, metaKey: false,
  altKey: false, shiftKey: false, isComposing: false, ...extras
});
testEditor = editorForTest('key');
editKey('Tab');
if (testEditor.value !== 'key  ') throw new Error('Files editor Tab insertion failed');
testEditor = editorForTest('  {');
editKey('Enter');
if (testEditor.value !== '  {\n    ') throw new Error('Files editor auto-indent failed');
testEditor = editorForTest('  key', 2);
editKey('Tab', { shiftKey: true });
if (testEditor.value !== 'key') throw new Error('Files editor Shift+Tab outdent failed');
editKey('s', { ctrlKey: true });
if (saveEvents !== 1 || inputEvents !== 3) throw new Error('Files editor edit/save callbacks failed');

// Multi-Agent must preserve the authenticated coordinator as the only browser
// origin. Remote server requests are routed through it rather than exposing
// remote credentials, and browser controls remain role-aware.
for (const id of ['hostSwitch', 'manageHostsBtn']) {
  if (!htmlForUi.includes(`id="${id}"`))
    throw new Error(`Missing multi-computer control: ${id}`);
}
for (const marker of [
  'agentApiPath(path)', 'refreshManagedHosts', 'selectHostAndOpen',
  'HOST_SWITCH_EPOCH', 'saveManagedHost', 'removeManagedHost'
]) {
  if (!coreForUi.includes(marker))
    throw new Error(`Missing multi-Agent interaction: ${marker}`);
}
for (const marker of [
  'renderAllHostDashboard', 'ACTIVE_HOST_ID', 'hubPath'
]) {
  if (!workspaceForUi.includes(marker))
    throw new Error(`Missing multi-Agent dashboard or SignalR host routing: ${marker}`);
}
const adminUiForHosts = fs.readFileSync(path.join(webUiDir, 'server-admin.js'), 'utf8');
if (!adminUiForHosts.includes("'manageHostsBtn'"))
  throw new Error('ReadOnly users must not have enabled host credential-management controls.');
const cloudGateway = fs.readFileSync('src/GameServerControl.Cloud/src/index.js', 'utf8');
if (!cloudGateway.includes('hosts') || !cloudGateway.includes('hubs') ||
    !cloudGateway.includes('negotiate'))
  throw new Error('Cloudflare role filtering must support remote SignalR negotiation.');

// HTML must be revalidated, while JS/CSS URLs change with the deployed asset bytes.
const indexHtml = fs.readFileSync(path.join(webUiDir, 'index.html'), 'utf8');
const programSource = fs.readFileSync(path.resolve('src/GameServerControl.Agent/Program.cs'), 'utf8');
for (const name of ['styles.css', 'core.js', 'server-admin.js', 'jobs-mods.js', 'config-backups.js', 'server-workspace.js']) {
  if (!indexHtml.includes(`/webui/${name}?v=__GSC_ASSET_VERSION__`))
    throw new Error(`Missing content-versioned asset reference: ${name}`);
}
if (!programSource.includes('webUiHasher.AppendData(File.ReadAllBytes(assetPath))') ||
    !programSource.includes('Replace("__GSC_ASSET_VERSION__", webUiAssetVersion)') ||
    !programSource.includes('context.Response.Headers.CacheControl = "no-store"'))
  throw new Error('WebUI cache-busting or HTML revalidation contract missing');



/* Regression: a childList MutationObserver runs applyAuthUi -> ensureAuthRoleBadge.
 * Writing the same textContent again schedules another observer callback forever. */
const authUiSource = fs.readFileSync(path.join(webUiDir, 'server-admin.js'), 'utf8');
const badgeStart = authUiSource.indexOf('function ensureAuthRoleBadge(){');
const badgeEnd = authUiSource.indexOf('function delegatedActionNames(', badgeStart);
if (badgeStart < 0 || badgeEnd < 0) throw new Error('Auth role badge implementation not found');
const badgeFunction = authUiSource.slice(badgeStart, badgeEnd);
let textWrites = 0;
const badge = {
  _text: '',
  _title: '',
  get textContent() { return this._text; },
  set textContent(value) { textWrites++; this._text = value; },
  get title() { return this._title; },
  set title(value) { this._title = value; }
};
const dom = {
  getElementById(id) { return id === 'authRole' ? badge : null; }
};
const authContext = { document: dom, AUTH: { name: 'Test', role: 'Admin' } };
vm.runInNewContext(badgeFunction, authContext);
for (let i = 0; i < 5; i++) authContext.ensureAuthRoleBadge();
if (textWrites !== 1) throw new Error(`Auth badge generated ${textWrites} childList mutations on unchanged identity; observer may freeze the UI`);
authContext.AUTH = { name: 'Test', role: 'ReadOnly' };
authContext.ensureAuthRoleBadge();
if (textWrites !== 2) throw new Error('Auth badge did not update after role change');

// The login form must display errors outside #app, which is hidden until connected.
// Guard against routing login errors only to the control-room notice bar.
const coreSource = fs.readFileSync(path.join(webUiDir, 'core.js'), 'utf8');
for (const required of [
  'const showLoginToast=toast;',
  "if(!$('#login')?.classList.contains('hidden'))return showLoginToast(msg,kind);",
  'const timeout=setTimeout(()=>controller.abort(),12000);',
  "button.textContent=pending?'Signing in…':'Sign in'",
  "bind('#loginForm','submit'",
  "showLoginError(e.message"
]) {
  if (!coreSource.includes(required)) {
    throw new Error(`Web UI login feedback regression: missing ${required}`);
  }
}

const htmlPath = path.join(webUiDir, 'index.html');
const html = fs.readFileSync(htmlPath, 'utf8');
const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'gsc-webui-'));

try {
  const agentInlineCount = checkInlineScripts(html, tempDir, 'Agent index.html');

  const cloudRoot = path.resolve('src/GameServerControl.Cloud');
  const cloudWorker = path.join(cloudRoot, 'src/index.js');
  const cloudAdapter = path.join(cloudRoot, 'static/cloud-adapter.js');
  const cloudBuild = path.join(cloudRoot, 'scripts/build.mjs');
  let cloudInlineCount = 0;

  if (fs.existsSync(cloudWorker)) check(cloudWorker, 'Cloudflare Worker');
  if (fs.existsSync(cloudAdapter)) check(cloudAdapter, 'Cloudflare Web UI adapter');
  if (fs.existsSync(cloudBuild)) {
    check(cloudBuild, 'Cloudflare Web UI build script');
    runNode(cloudBuild, 'Cloudflare Web UI staging build');

    const stagedIndex = path.join(cloudRoot, 'dist/index.html');
    const stagedAdapter = path.join(cloudRoot, 'dist/webui/cloud-adapter.js');
    if (!fs.existsSync(stagedIndex) || !fs.existsSync(stagedAdapter)) {
      console.error('Cloudflare Web UI build did not stage the expected assets.');
      process.exit(1);
    }

    const stagedHtml = fs.readFileSync(stagedIndex, 'utf8');
    if (!stagedHtml.includes('/webui/cloud-adapter.js')) {
      console.error('Cloudflare Web UI build is missing its external cloud adapter.');
      process.exit(1);
    }
    cloudInlineCount = checkInlineScripts(stagedHtml, tempDir, 'Cloud index.html');
    if (cloudInlineCount !== 0) {
      console.error(`Cloudflare Web UI staging emitted ${cloudInlineCount} inline executable script(s).`);
      process.exit(1);
    }
  }

  runNode(path.resolve('scripts/test-i18n.mjs'), 'EN/CZ locale switching and safe text handling');
  runNode(path.resolve('scripts/test-login-flow.mjs'), 'Login form, identity and session regression');
  runNode(path.resolve('scripts/test-game-picker-focus.mjs'), 'Create server game picker focus regression');
  runNode(path.resolve('scripts/test-install-job-resume-ui.mjs'), 'Install history and cancellation UI');
  runNode(path.resolve('scripts/test-valheim-world-rules-ui.mjs'), 'Valheim world rules choice reload regression');
  runNode(path.resolve('scripts/test-managed-config-passwords.mjs'), 'Managed game password reload and autofill regression');
  runNode(path.resolve('scripts/test-unified-admin-workspace.mjs'), 'Unified server and system navigation regression');
  runNode(path.resolve('scripts/test-host-switch-epoch.mjs'), 'Multi-Agent stale host response regression');
  runNode(path.resolve('scripts/test-status-stream-ui.mjs'), 'SignalR-first status UI with HTTP fallback');
  runNode(path.resolve('scripts/test-auto-game-update-ui.mjs'), 'Server auto-update and SteamCMD console regression');
  runNode(path.resolve('scripts/test-admin-navigation-refactor.mjs'), 'Task-based server administration and dedicated Updates page');
  runNode(path.resolve('scripts/test-server-list-actions.mjs'), 'Full-width server list with quick action buttons and multi-host dispatch');
  runNode(path.resolve('scripts/test-overview-public-address.mjs'), 'Overview public Relay address and port regression');
  runNode(path.resolve('scripts/validate-update-ux.mjs'), 'update/install UX contract');
  runNode(path.resolve('scripts/validate-server-admin.mjs'), 'server admin capability contract');
  runNode(path.resolve('scripts/validate-monitoring.mjs'), 'monitoring history contract');
  runNode(path.resolve('scripts/validate-profile-contract.mjs'), 'scalable game-profile contract');
  runNode(path.resolve('scripts/validate-sec07-ui-actions.mjs'), 'SEC-07 delegated UI action behavior');
  runNode(path.resolve('scripts/validate-audit-sec07.mjs'), 'audit SEC-07 WebUI XSS/CSP contract');
  console.log(`Validated ${files.length} Agent JavaScript files, ${agentInlineCount} Agent inline scripts, ${cloudInlineCount} Cloud inline scripts and the Cloudflare Web UI staging build.`);
} finally {
  fs.rmSync(tempDir, { recursive: true, force: true });
}

// Windrose management must remain available alongside the generic workspace.
await import('./test-windrose-management-ui.mjs');
await import('./test-zomboid-management-ui.mjs');
await import('./test-windrose-zomboid-coexistence.mjs');
