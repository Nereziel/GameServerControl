import fs from 'node:fs';
import path from 'node:path';

const root = process.cwd();
const read = relative => fs.readFileSync(path.join(root, relative), 'utf8');
const endpoints = read('src/GameServerControl.Agent/Config/AgentSettingsEndpoints.cs');
const relayUi = read('src/GameServerControl.Agent/WebUi/jobs-mods.js');
const shell = read('src/GameServerControl.Agent/WebUi/index.html');
const core = read('src/GameServerControl.Agent/WebUi/core.js');

const failures = [];
const requireText = (source, needle, label) => {
  if (!source.includes(needle)) failures.push(`Missing ${label}: ${needle}`);
};

requireText(endpoints, 'api.MapGet("/settings/public-relay"', 'global Relay settings GET endpoint');
requireText(endpoints, 'api.MapPut("/settings/public-relay"', 'global Relay settings PUT endpoint');
requireText(shell, 'id="tabSystem"', 'single global Settings navigation item');
requireText(shell, 'id="settingsRoot"', 'Relay integrated into the global Settings view');
requireText(core, 'renderGlobalSettings();', 'global Settings renders Relay');
requireText(relayUi, "showView('system')", 'server Relay link opens global Settings');
requireText(relayUi, '/api/settings/public-relay', 'Settings UI Relay API usage');
requireText(relayUi, 'JSON.stringify({enabled,publicPorts})', 'per-server Relay-only save payload');

if (shell.includes('id="tabSettings"') || shell.includes('id="settingsView"') || relayUi.includes('installGlobalSettingsView'))
  failures.push('Duplicate global Settings navigation must not be injected');

for (const legacyId of ['swRelayUrl', 'swRelayToken', 'swRelayTarget', 'swRelayPublicAddress']) {
  if (relayUi.includes(legacyId)) failures.push(`Per-server Relay UI still owns global field: ${legacyId}`);
}

if (failures.length) {
  console.error('Global Settings contract failures:');
  for (const failure of failures) console.error(` - ${failure}`);
  process.exit(1);
}

console.log('Global Settings ownership contract OK.');

// Exercise the new security screen with mocked browser/API state. A stale
// response or a stale control from another Agent must never be able to save.
const { default: vm } = await import('node:vm');
const { default: assert } = await import('node:assert/strict');
const start = relayUi.indexOf('async function renderRelaySecurity(mount)');
const end = relayUi.indexOf('/* Public VPS relay controls.',start);
assert.ok(start>=0&&end>start);
const mount={isConnected:true,dataset:{},innerHTML:''};
const controls={'#relaySecuritySettings':mount,'#relayStrict':{checked:true},
  '#relayDestIp':{value:'198.51.100.1'},'#relayLease':{value:'300'}};
const calls=[],pending=[],toasts=[];
const context={window:{},HOST_SWITCH_EPOCH:1,isReadOnly:()=>false,$:key=>controls[key],
  api:(url,opts)=>{calls.push({url,opts});return new Promise(resolve=>pending.push(resolve))},
  esc:x=>String(x).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('"','&quot;'),
  uiAction:name=>`data-gsc-action="${name}"`,relayDisplayRange:(a,b)=>a===b||b==null?String(a):a+'-'+b,
  toast:(...args)=>toasts.push(args),renderGlobalSettings:async()=>{}};
vm.createContext(context);
vm.runInContext(relayUi.slice(start,end),context);
const info={settings:{strictForwarding:true,publicIpv4:'198.51.100.1',leaseSeconds:300},
  diagnostics:{backend:'nf_tables',guardPresent:true,forwardPolicy:'DROP',warnings:['<unsafe>']},
  activeRoutes:[{serverId:'<world>',targetAddress:'100.64.10.2',ports:[{protocol:'Udp',publicPort:7777,targetPort:8888}]}],
  inactiveRoutes:[]};
let rendering=context.renderRelaySecurity(mount);
pending.shift()(info);
await rendering;
assert.ok(mount.innerHTML.includes('id="relayStrict"')&&mount.innerHTML.includes('value="300"'));
assert.ok(mount.innerHTML.includes('&lt;world&gt;')&&mount.innerHTML.includes('&lt;unsafe&gt;'));
assert.equal(mount.dataset.relayEpoch,'1');
let saving=context.window.saveRelaySecurity();
assert.deepEqual(JSON.parse(calls.at(-1).opts.body),info.settings);
pending.shift()(info.settings);
await saving;
assert.equal(toasts.at(-1)[1],'ok');
controls['#relayLease'].value='10';
await context.window.saveRelaySecurity();
assert.equal(toasts.at(-1)[1],'err');
const before=calls.length;
context.HOST_SWITCH_EPOCH=2;
await context.window.saveRelaySecurity();
assert.equal(calls.length,before,'stale host must not receive a save');
rendering=context.renderRelaySecurity(mount);
context.HOST_SWITCH_EPOCH=3;
pending.shift()(info);
await rendering;
assert.equal(mount.dataset.relayEpoch,undefined,'stale response must not arm a save');
console.log('Relay security UI validation, escaping, payload and host-switch protection passed.');
context.isReadOnly=()=>true;
mount.dataset.relayEpoch=String(context.HOST_SWITCH_EPOCH);
const readOnlyBefore=calls.length;
await context.window.saveRelaySecurity();
assert.equal(calls.length,readOnlyBefore,'ReadOnly must not send a security mutation');
