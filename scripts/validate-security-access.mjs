import fs from 'node:fs';

const program = fs.readFileSync('src/GameServerControl.Agent/Program.cs', 'utf8');
const audit = fs.readFileSync('src/GameServerControl.Agent/Auth/AuditLogger.cs', 'utf8');
const roles = fs.readFileSync('src/GameServerControl.Agent/Auth/RoleEnforcementMiddleware.cs', 'utf8');
const browserSession = fs.readFileSync('src/GameServerControl.Agent/Auth/BrowserSessionStore.cs', 'utf8');
const localWebUi = fs.readFileSync('src/GameServerControl.Agent/WebUi/core.js', 'utf8');
const traySource = fs.readFileSync('src/GameServerControl.Tray/Program.cs', 'utf8');
const hub = fs.readFileSync('src/GameServerControl.Agent/Hubs/StatusHub.cs', 'utf8');
const example = fs.readFileSync('src/GameServerControl.Agent/appsettings.json.example', 'utf8');
const agentSurface = program + '\n' + audit;

function requireToken(source, token, message) {
  if (!source.includes(token)) throw new Error(`${message}: missing ${token}`);
}
function rejectToken(source, token, message) {
  if (source.includes(token)) throw new Error(`${message}: unexpected ${token}`);
}

requireToken(program, 'api.MapGet("/auth/me"', 'Authenticated identity endpoint must use endpoint routing');
requireToken(program, 'app.MapGroup("/api").RequireAuthorization()', 'Identity route must require authentication');
rejectToken(audit, 'HandleCompleteDeleteAsync', 'Audit middleware must not dispatch permanent deletion');
rejectToken(audit, 'HandleAuthMeAsync', 'Audit middleware must not dispatch identity discovery');
if (!(program.indexOf('app.UseAuthentication();') < program.indexOf('app.UseMiddleware<AuditMiddleware>();') &&
      program.indexOf('app.UseMiddleware<AuditMiddleware>();') < program.indexOf('app.UseAuthorization();')))
  throw new Error('Audit must observe authorization outcomes after authentication.');
requireToken(agentSurface, 'TokenAuthHandler.TokenIdClaim', 'Identity endpoint must surface the authenticated token id');
requireToken(agentSurface, 'TokenAuthHandler.RoleClaim', 'Identity endpoint must surface the authenticated role');
requireToken(program, 'api.MapPost("/servers/{id}/delete-completely"', 'Permanent deletion must use endpoint routing');

requireToken(hub, '[Authorize(Policy = "admin")]', 'Interactive SignalR console input must remain Admin-only');
requireToken(hub, 'SendConsoleInput', 'Interactive SignalR console input contract is required');
rejectToken(roles, 'IsReadOnlyControlPost', 'ReadOnly API policy must not bypass normal Admin enforcement for tail control');
rejectToken(roles, '/logs/tail', 'ReadOnly API policy must not special-case the shared log-tail control endpoint');
requireToken(hub, '_logTail.Subscribe(serverId, Context.ConnectionId)', 'ReadOnly LogOnly lifecycle must be tied to the authenticated SignalR connection');
requireToken(hub, '_logTail.UnsubscribeConnection(Context.ConnectionId)', 'SignalR disconnect must release LogOnly tail ownership');

requireToken(roles, 'string.Equals(p, "/api/discover", StringComparison.OrdinalIgnoreCase)',
  'ReadOnly host discovery must be blocked before it can reveal filesystem paths');
requireToken(roles, 'IsInstallJobEndpoint(p)',
  'ReadOnly install-job details must be blocked before job lookup');
requireToken(roles, 'private const string InstallJobPrefix = "/api/servers/install/"',
  'Install-job ReadOnly guard must be scoped to the install progress route');
requireToken(roles, 'InvokeWithRedactedModsAsync(ctx)',
  'ReadOnly mod listing must pass through response redaction');
requireToken(roles, 'root["modsFolder"] = null;',
  'ReadOnly mod listing must not expose the absolute mods folder');

requireToken(audit, 'Agent:CloudGateway:TrustedTokenIds', 'Cloud audit identity must be bound to explicitly trusted Agent token ids');
requireToken(audit, '_trustedGatewayTokenIds.Contains(tokenId)', 'Cloud audit headers must be tied to the authenticated trusted token id');
requireToken(audit, 'TokenAuthHandler.TokenIdClaim', 'Audit entries must record authenticated token ids');
requireToken(audit, 'TokenAuthHandler.RoleClaim', 'Audit entries must record authenticated token roles');
requireToken(audit, 'AuditRetentionDays', 'Audit logs must have bounded retention');
requireToken(audit, 'PruneOldLogs', 'Audit retention must be actively enforced');
requireToken(audit, 'cloudflare-worker', 'Cloud gateway audit marker is required');

requireToken(example, '"AuditRetentionDays"', 'Example config must document audit retention');
requireToken(example, '"CloudGateway"', 'Example config must document trusted cloud gateway token ids');
requireToken(example, '"TrustedTokenIds"', 'Example config must document trusted cloud gateway token ids');

console.log('Security/access contract OK.');

for (const [token, label] of [
  ['ImportSubjectPublicKeyInfo', 'remembered browser keys must be checked as public ECDSA keys'],
  ['DSASignatureFormat.IeeeP1363FixedFieldConcatenation', 'challenge signatures must use a strict ECDSA format'],
  ['_challenges.Remove(id, out var expected)', 'one-time challenge must be consumed atomically'],
  ['Hash(originalCredential)', 'originating Admin token must only be stored by hash'],
  ['SecretFilePermissions.WriteAllTextAtomic', 'browser session hashes need restricted storage'],
  ['IsAdminCredentialHashActive', 'browser sessions must follow origin token revocation'],
  ['System.Net.IPAddress.IsLoopback', 'browser session endpoints must restrict to loopback'],
  ['OperatingSystem.IsWindows()', 'browser session endpoints must be Windows-only']
]) requireToken(browserSession, token, label);
requireToken(localWebUi, "if(await restoreBrowserLogin())", 'Web UI must restore a previously authorized local browser session');
requireToken(localWebUi, "indexedDB.open('gsc-local-browser-v1'", 'Private signing key must be stored by browser origin and port');
requireToken(localWebUi, "crypto.subtle.generateKey({name:'ECDSA',namedCurve:'P-256'},false", 'Persisted browser private key must be non-exportable');
requireToken(localWebUi, "crypto.subtle.sign(", 'The browser must sign a one-time challenge');
requireToken(localWebUi, "/auth/browser-key/redeem", 'Restoration must verify a signed challenge');
requireToken(localWebUi, "/auth/browser-key/forget", 'Logout must revoke remembered local browser sessions');
rejectToken(traySource, '?token=', 'Tray must never inject the full Agent API token into a browser URL');
rejectToken(localWebUi, 'localStorage.setItem', 'Persistent browser bearer credentials must remain forbidden');
rejectToken(browserSession, 'Response.Cookies', 'No cookie-based localhost sessions shared between ports');
console.log('Local browser session security contract OK.');
