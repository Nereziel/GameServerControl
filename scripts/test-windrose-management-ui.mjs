import fs from 'node:fs';
import assert from 'node:assert/strict';
const ui = fs.readFileSync('src/GameServerControl.Agent/WebUi/server-workspace.js','utf8');
const schema = fs.readFileSync('src/GameServerControl.Shared/ConfigSchema.cs','utf8').split('ConfigSchema Windrose =')[1];
for (const key of ['PersistentServerId','WorldIslandId','InviteCode','UserSelectedRegion','P2pProxyAddress','UseDirectConnection','DirectConnectionServerAddress','DirectConnectionServerPort','DirectConnectionProxyAddress','AutoLoadLatestBackupIfHasBroken','CanLaunchMultipleServerInstances','WorldName'])
  assert(schema.includes('"'+key+'"'), 'Missing '+key);
for (const token of ["['worlds', 'Worlds']",'/windrose/worlds','/windrose/archived-worlds','/windrose/import','windroseWorldRename','Restore world','windroseManaged'])
  assert(ui.includes(token), 'Missing '+token);
assert(ui.includes("processState !== 'NotRunning'"), 'Stopped-only world actions required');
console.log('Windrose settings, world management and stopped-only UI contract OK.');
