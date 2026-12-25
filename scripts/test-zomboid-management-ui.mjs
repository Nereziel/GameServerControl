import fs from 'node:fs';
import assert from 'node:assert/strict';
const ui=fs.readFileSync('src/GameServerControl.Agent/WebUi/server-workspace.js','utf8');
for(const part of ["['worlds', 'Worlds']","renderZomboidWorlds","/zomboid/worlds","/zomboid/archived-worlds","/zomboid/import","/zomboid/workshop","zomboidSaveWorkshop","zomboidRcon","player.name : player.steamId","processState !== 'NotRunning'"])
  assert.ok(ui.includes(part),part);
assert.ok(ui.includes("isReadOnly()"));
console.log('Project Zomboid workspace, stopped-only world and Workshop actions, and username RCON contract OK.');
