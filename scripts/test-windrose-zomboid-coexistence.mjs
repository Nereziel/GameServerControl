import fs from 'node:fs';
import vm from 'node:vm';
import assert from 'node:assert/strict';

const source = fs.readFileSync('src/GameServerControl.Agent/WebUi/server-workspace.js', 'utf8');
const extract = (start, end) => {
  const from = source.indexOf(start);
  const to = source.indexOf(end, from);
  assert.ok(from >= 0 && to > from, start);
  return source.slice(from, to);
};
const body = { innerHTML: '' };
let readOnly = false;
let selected;
const ctx = vm.createContext({
  SERVER_WORKSPACE: { renderToken: 0 },
  GSCUX: { actions: {} },
  STATUS: {},
  profileFor: def => def.profile,
  isReadOnly: () => readOnly,
  $: selector => selector === '#swTabBody' ? body : null,
  api: async () => ({ schema: { sections: [] }, values: {} }),
  uiAction: () => '',
  esc: String,
  renderWindroseWorlds: async () => { selected = 'windrose'; },
  renderZomboidWorlds: async () => { selected = 'zomboid'; },
  renderZomboidSpawn: async () => { selected = 'spawn'; },
  renderZomboidWorkshop: async () => { selected = 'workshop'; },
  renderServerMods: () => { selected = 'genericMods'; },
});
vm.runInContext([
  extract('function serverWorkspaceStatus(', '// Keep existing leaf routes'),
  extract('async function renderServerWorkspaceTab(', '// The public join address comes exclusively'),
  extract('async function renderServerConfig(', 'async function serverWorkspaceSaveConfig('),
].join('\n'), ctx);

const windrose = { id: 'wr', steamAppId: '4129620', hostingMode: 'BareMetal', profile: { key: 'windrose', caps: { config: true } } };
const zomboid = { id: 'pz', steamAppId: '380870', hostingMode: 'BareMetal', profile: { key: 'projectzomboid', caps: { config: true, mods: true } } };
const generic = { id: 'other', profile: { key: 'generic', caps: { config: true, mods: true } } };
const hasTab = (def, tab) => ctx.serverWorkspaceTabs(def).some(([key]) => key === tab);
for (const [def, expected] of [[windrose, 'windrose'], [zomboid, 'zomboid']]) {
  assert.equal(ctx.serverWorkspaceTabs(def).filter(([key]) => key === 'worlds').length, 1);
  await ctx.renderServerWorkspaceTab(def, 'worlds');
  assert.equal(selected, expected);
  for (const processState of ['Running', 'Unknown', 'NotRunning']) {
    ctx.STATUS[def.id] = { processState };
    await ctx.renderServerConfig(def, body);
    assert.equal(/<button class="btn primary" disabled/.test(body.innerHTML), processState !== 'NotRunning');
    assert.match(body.innerHTML, /<button class="btn" disabled/);
    assert.equal(body.innerHTML.includes('pzConfigFilter'), def === zomboid);
  }
  readOnly = true;
  await ctx.renderServerConfig(def, body);
  assert.match(body.innerHTML, /<button class="btn primary" disabled/);
  assert.equal(hasTab(def, 'spawn'), false);
  readOnly = false;
}
assert.equal(hasTab(windrose, 'spawn'), false);
assert.equal(hasTab(zomboid, 'spawn'), true);
assert.equal(hasTab(generic, 'worlds'), false);
await ctx.renderServerWorkspaceTab(zomboid, 'spawn');
assert.equal(selected, 'spawn');
await ctx.renderServerWorkspaceTab(zomboid, 'mods');
assert.equal(selected, 'workshop');
await ctx.renderServerWorkspaceTab(generic, 'mods');
assert.equal(selected, 'genericMods');
ctx.STATUS[generic.id] = { processState: 'Running' };
await ctx.renderServerConfig(generic, body);
assert.doesNotMatch(body.innerHTML, /<button class="btn(?: primary)?" disabled/);
console.log('Windrose and Project Zomboid coexistence: world routing, stopped-only configuration, spawn and Workshop dispatch OK.');
