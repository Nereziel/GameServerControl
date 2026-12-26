# GameServerControl

GameServerControl is a self-hosted game-server control panel built around an **Agent + HTTP API + Web UI**. There is no desktop client requirement: install the Agent on the game-server host and manage it from a browser. On Windows, the privileged Agent acts as the host control service while each BareMetal game server runs through its own low-privilege Runner service identity. Windows can optionally run a small tray helper for local Agent controls and opening the browser dashboard.

## Architecture

```text
Browser
   │
   ▼
GameServerControl Web UI
   │  same-origin HTTP / SignalR
   ▼
GameServerControl Agent (Windows: privileged control service)
   ├─ host/service/firewall/update control
   ├─ SteamCMD installs / updates
   ├─ backups, schedules and game configuration
   ├─ mod management
   ├─ authenticated API + live status
   └─ Windows BareMetal
        └─ per-server GameServerControl Runner (low-privilege virtual account)
             └─ game process / mods

Windows tray helper (optional)
   ├─ opens the Web UI
   ├─ shows Agent service status
   ├─ Start / Stop / Restart Agent
   └─ launches GameServerControl updater

Public Linux VPS Relay (optional)
   ├─ receives desired routes from the Agent over Tailscale
   ├─ opens/closes public game forwarding with server lifecycle
   └─ DNAT + FORWARD + MASQUERADE through tailscale0
```

The built-in web dashboard is served by the Agent itself. For remote/public access, keep the Agent private and use the Cloudflare Access/Worker with the VPS HTTPS gateway and Tailscale, or another authenticated reverse proxy.

## Supported hosts

- Windows Server / Windows 10/11: full Agent feature set, including Hyper-V integration where configured, plus the optional tray helper.
- Linux: Agent, API and Web UI; Hyper-V and Windows tray features are unavailable.
- Linux VPS: optional `GameServerControl.Relay` for exposing game ports from a public VPS through Tailscale to a GameServerControl Agent host.
- Release artifacts bundle .NET 10 LTS (Agent, Runner, Relay and Tray); no preinstalled .NET runtime or PowerShell 7 is required. The Agent embeds PowerShell 7.6 LTS. Windows installation continues to use Windows PowerShell 5.1.
- Hosts must meet the [.NET 10 supported OS and native dependency requirements](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md); release binaries target x64. Older unsupported operating systems are not guaranteed to work.

## Project Zomboid dedicated server (Windows)

Choose **Project Zomboid** in Add server → Install (Steam app 380870).
The Windows Runner uses the bundled Java executable and reads the installed
vendor launch arguments from StartServer64.bat without executing a shell.
Start once and complete initial administrator setup in the interactive console,
then stop cleanly before configuration and world operations.

- **Game settings:** dynamic editor for generated profile INI and literal
  SandboxVars.lua fields, including new keys shipped by the installed version.
  Java heap size is editable in MiB. A separate Spawn locations editor supports
  literal spawn region and spawn point tables without accepting executable Lua. The game regenerates defaults on first
  start; malformed or nonliteral custom Lua is preserved, not executed or edited.
- **Worlds:** select a profile, create a fresh world using active settings, rename,
  reset, archive and recover. Import a ZIP with one matching profile under
  Server/, Saves/Multiplayer/ and optionally db/; no overwrite, 100 MiB compressed
  and 4 GiB expanded limit. For larger saves use a stopped server and local copy.
- **Mods:** enter Steam Workshop IDs, in-game Mod IDs and map order separately.
  The game downloads/updates Workshop items at startup; removing an ID disables
  it without deleting cached files. The Workshop tab is an ID editor, not a
  marketplace browser.
- **RCON:** configure the generated RCONPort and RCONPassword; the Agent uses
  localhost only. Standard player actions use usernames; arbitrary admin
  commands (including whitelist and access levels) are available through RCON.
- **Backups:** the isolated cache directory includes all profile settings, world
  saves, player/whitelist databases and archived worlds. Stop the server for
  consistent snapshots, including scheduled backup jobs. Config/world/mod changes
  take a complete safety copy first. Backups contain secrets; restrict access.

The native Windows server must still be verified against the actual installed
Steam depot. Linux hosting is not part of this managed integration.

## Windrose dedicated server

On Windows, choose **Windrose** in Add server → Install. The Agent installs
Steam app `4129620` anonymously through SteamCMD, registers the actual shipping
executable, and exposes the game log from `R5/Saved/Logs/R5.log`. Allow at least
35 GB of disk space. Start the server once, then stop it to generate both JSON
configuration files. Use the invite code shown in Configuration to join the server.

- Use **Configuration → Game settings** while stopped: server name, player limit,
  invite code, password, region, bind addresses, direct-connection mode/port,
  automatic recovery, multiple-instance opt-in, active-world name and difficulty
  settings. The persistent server ID and active-world ID are displayed read-only.
  Direct IP automatically reserves the same TCP and UDP port (default 7777).
  Router forwarding remains an administrator task.
- Use **Configuration → Worlds** to list existing worlds, select the active one,
  rename, archive inactive worlds, recover archived worlds and import a world ZIP
  (100 MiB compressed / 2 GiB expanded, matching the installed version). Create
  a new world in the Windrose game client and import it; the server's first
  start creates its initial world. No undocumented world database generation is used.
- World settings and renames create a complete safety backup and automatically run
  the installed vendor `R5WorldDescriptionUpdater.exe` under the per-server
  low-privilege Runner. An updater failure is reported; restore the safety archive
  before restarting if needed.
- **Maintenance → Backups** includes all of `R5/Saved` and the generated
  `ServerDescription.json`. Backups require a stopped game for database consistency.
  Restores take a safety copy first and synchronize network reservations; legacy
  saves-only archives leave the current server description intact.
- Linux uses the official Windrose Docker image; its container lifecycle is
  not integrated with this SteamCMD installer. RCON and Hyper-V managed config
  are not supported.

See the [official dedicated server guide](https://playwindrose.com/dedicated-server-guide).

## Release validation

The Release workflow validates the exact selected commit, including the full Windows/Linux runtime integration suite and a real Windows Task Scheduler callback. Each platform starts its self-contained Agent payload on an isolated loopback port, checks authenticated health/version, UI assets and access restrictions, then simulates replacing the payload using the installer state-copy function and verifies the preserved credentials.

For a non-publishing release rehearsal, manually run **Release** from main with an unused stable SemVer tag and leave **validate_only** enabled (the default). It builds and tests the packages without creating a Git tag or GitHub Release. Publishing requires explicitly disabling that option or pushing a release tag. The package rehearsal also downloads the **official v1.2.1 Agent asset**, verifies its pinned SHA-256, starts it with synthetic credentials, upgrades that state into the candidate payload, and verifies a rollback to the untouched previous payload after rejecting a mismatched candidate version. For the historical v1.2.1 process only, the fixture uses restart-only configuration loading to avoid its known encrypted-configuration watcher issue. A bounded read-only workload verifies continued responses, memory bounds and that audit mutation logs do not grow from reads. CI exercises native SCM/systemd services in disposable GitHub-hosted VMs, retaining a stable executable path while swapping and restoring payload directories and running the actual installer health gate. Linux uses a temporary dedicated unprivileged user and the production unit hardening. The Windows fixture uses LocalSystem. Fixtures are removed afterward and the service mode refuses non-hosted environments. This does not execute the full production installer, exercise real game workloads or verify per-server Runner rollback on a deployed host.

The **Agent soak test** workflow runs a ten-minute native-service workload for changes to its test harness and can be dispatched manually for 120 to 14400 seconds, without publishing anything. The empty-server smoke is a regression guard, not a performance benchmark or a replacement for live game-server monitoring.

## Windows install / update

Open ordinary **PowerShell** (no Administrator window needed). Copy the following command and press Enter. The same command installs or updates GameServerControl, automatically selects the latest stable release (v1.2.3 or newer), verifies the installer against GitHub's published SHA-256 asset digest, and requests UAC for service operations. No manual download or permanent execution-policy change is required.

```powershell
& { $ErrorActionPreference='Stop'; $r=Invoke-RestMethod -UseBasicParsing 'https://api.github.com/repos/Nereziel/GameServerControl/releases/latest'; if ($r.tag_name -notmatch '^v\d+\.\d+\.\d+$' -or [version]($r.tag_name.Substring(1)) -lt [version]'1.2.3') { throw 'Windows setup requires release v1.2.3 or newer.' }; $a=@($r.assets | Where-Object name -ceq 'GameServerControl-Install-Windows.ps1'); if ($a.Count -ne 1 -or $a[0].digest -notmatch '^sha256:[0-9a-fA-F]{64}$') { throw 'Installer or SHA-256 digest missing.' }; $p=Join-Path ([IO.Path]::GetTempPath()) ('gsc-'+[guid]::NewGuid().ToString('N')+'.ps1'); $old=$env:GSC_VERSION; $repo=$env:GSC_REPO; try { Invoke-WebRequest -UseBasicParsing -Uri $a[0].browser_download_url -OutFile $p; if ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash -ne $a[0].digest.Substring(7)) { throw 'Installer SHA-256 mismatch.' }; $env:GSC_VERSION=$r.tag_name; $env:GSC_REPO='Nereziel/GameServerControl'; & (Join-Path ([Environment]::SystemDirectory) 'WindowsPowerShell\v1.0\powershell.exe') -NoProfile -ExecutionPolicy Bypass -File $p; if ($LASTEXITCODE -ne 0) { throw "Setup failed (exit $LASTEXITCODE)." } } finally { $env:GSC_VERSION=$old; $env:GSC_REPO=$repo; Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue } }
```

Existing configuration and game data are retained. For a custom installation path, keep the existing `GSC_INSTALL` override. The command pins the selected release for the installer and restores any previous release/repository overrides afterward. If the installer digest is absent or mismatched it stops without executing the downloaded script. Trust the official GitHub repository; a digest from GitHub is an integrity check, not an independent code signature.

For offline/manual verification, download the installer and `SHA256SUMS` from the same versioned [GitHub Release](https://github.com/Nereziel/GameServerControl/releases/latest), verify its hash, and execute the local file. Do not pipe mutable `main` branch script text into `iex`.

Default locations:

```text
C:\GameServerControl\Agent
C:\GameServerControl\Runner
C:\GameServerControl\Tray
C:\ProgramData\GameServerControl\Runners\<server-hash>
C:\GameServers\<game>
```

The installer:

- downloads and SHA-256 verifies the self-contained Agent and Runner release payloads,
- installs/configures private SteamCMD,
- registers `GameServerControlAgent` as the privileged Windows control service,
- installs the shared Runner payload; the Agent provisions one `GameServerControlRunner_<hash>` virtual-account service per Windows BareMetal server when needed,
- installs the small Windows tray helper when the release contains it,
- registers the tray helper for the current user's Windows sign-in,
- preserves Agent configuration, encrypted state and its backups, TLS certificate, remembered-browser records, installation history, diagnostics, audit logs and deletion recovery receipts during updates,
- creates a desktop shortcut to `http://localhost:5099/`,
- creates an external updater helper so the Agent can safely update itself.

After installation open:

```text
http://localhost:5099/
```

The tray icon can also open the dashboard. Its right-click menu provides Agent status, Start / Stop / Restart, one contextual update action (check for updates, or install a newer release after confirmation), and tray autostart control. Service-changing actions request administrator approval when needed. Exiting the tray icon does not stop the Agent or any game server.

### Open from Tray without signing in again

When signing into the **local Windows** WebUI (http://localhost:5099),
optionally select **Remember this browser on this Windows PC for 30 days**.
The Tray icon already opens this URL: subsequent clicks automatically restore
the authorized browser session without asking for the API token again.
The first Admin login is still required. **Sign out** forgets this browser.

The browser creates a **non-exportable ECDSA P-256 private key** and keeps it
in its origin-and-port-scoped IndexedDB. The Agent stores **only the public
key and a hash of the original Admin credential** in protected state storage.
Each subsequent opening requires a signed, single-use 30-second challenge,
then receives an eight-hour browser API credential. Remembered browser
registration expires after 30 days. Revoking the original Admin token or
signing out revokes remembered access. No permanent bearer token, refresh
token or remember cookie is stored in localStorage or placed in any URL.
The feature works only on direct localhost, not Tailscale/Cloudflare or
ReadOnly access. Use the same browser profile and leave the checkbox off
on shared Windows accounts.

The first successful start generates and persists an API token in:

```text
C:\GameServerControl\Agent\appsettings.json
```

### Editing protected Windows configuration

The Agent runs as LocalSystem. Its configuration and executable directory must not be writable by ordinary accounts; DPAPI machine scope alone does not provide per-user isolation. An unelevated editor can receive Access denied even if the signed-in user belongs to Administrators. Use the tray menu **Edit Agent configuration (Administrator)…** and approve UAC. Alternatively, open **PowerShell as Administrator** and run:

```powershell
notepad.exe 'C:\GameServerControl\Agent\appsettings.json'
```

Restart the Agent after editing appsettings.json. The file is intentionally not hot-reloaded, because the persisted encrypted secret envelopes must not replace the running process's decrypted configuration.

Use your actual installation path if customized. Do not grant `Users` or `Everyone` recursive access or take ownership of the entire directory merely to edit this file. Keep a protected backup of the configuration before editing. The same restriction applies to Agent backups; the per-server Runner ACLs are separate and must not be modified. On upgrades, the installer inspects existing Agent ACLs and preserves compliant descriptors (SYSTEM/Administrators full access, trusted ownership and safe inheritance). It repairs individual unsafe entries rather than recursively stripping all ACLs on every upgrade. Explicit grants to other accounts on privileged Agent files are not retained, and reparse points are rejected. If verification fails, the installer stops rather than widening access.

## Linux install

On a supported x64 Linux host with systemd, Bash, curl and sha256sum, use the following commands. They resolve the latest stable release, download the versioned installer and checksum manifest, verify the installer before executing it, and pin the archive download to the same release. The installer also verifies the release archive before stopping services or extracting it. Trust the GitHub release itself; the manifest provides integrity checking, not an independent signature.

```bash
(
  set -euo pipefail
  release=$(curl -fsSL -o /dev/null -w '%{url_effective}' https://github.com/Nereziel/GameServerControl/releases/latest)
  tag=${release##*/}  # Or set a specific release tag, e.g. v1.2.3.
  base="https://github.com/Nereziel/GameServerControl/releases/download/$tag"
  work=$(mktemp -d)
  trap 'rm -rf "$work"' EXIT
  cd "$work"
  curl -fsSLO "$base/SHA256SUMS"
  curl -fsSLO "$base/GameServerControl-Install-Linux.sh"
  grep -E '[[:space:]]\*?GameServerControl-Install-Linux\.sh$' SHA256SUMS | sha256sum --check --strict
  sudo env GSC_VERSION="$tag" bash ./GameServerControl-Install-Linux.sh
)
```

Then open the Agent's configured HTTP address in a browser.

## Public VPS Relay install

Use this on a public Linux VPS that is connected to the same Tailscale network as the GameServerControl Agent host:

```bash
(
  set -euo pipefail
  release=$(curl -fsSL -o /dev/null -w '%{url_effective}' https://github.com/Nereziel/GameServerControl/releases/latest)
  tag=${release##*/}  # Or set a specific release tag, e.g. v1.2.3.
  base="https://github.com/Nereziel/GameServerControl/releases/download/$tag"
  work=$(mktemp -d)
  trap 'rm -rf "$work"' EXIT
  cd "$work"
  curl -fsSLO "$base/SHA256SUMS"
  curl -fsSLO "$base/GameServerControl-Install-Relay.sh"
  grep -E '[[:space:]]\*?GameServerControl-Install-Relay\.sh$' SHA256SUMS | sha256sum --check --strict
  sudo env GSC_VERSION="$tag" bash ./GameServerControl-Install-Relay.sh
)
```

The Relay installer:

- downloads the self-contained `GameServerControl.Relay` release,
- detects the VPS public interface and Tailscale IPv4 address,
- enables IPv4 forwarding,
- installs and enables `gameservercontrol-relay.service`,
- binds the Relay API to the VPS Tailscale address on port `5100` by default,
- generates an API token on first install and preserves it during updates,
- manages only its own `GSC_RELAY_*` iptables chains and does not rewrite `/etc/ufw/before.rules`.

At the end of installation it prints the Relay API URL and token. Configure those on the Agent under `Agent:PublicRelay`, then enable **Public VPS relay** for the desired server in its Network workspace.

When an enabled game server starts, the Agent sends the desired route to the VPS Relay over Tailscale. The Relay creates DNAT/FORWARD/MASQUERADE rules for that server. When the server stops, the Agent removes the route again.

The VPS provider/cloud firewall must still allow the selected public game ports.

Relay game traffic stays in the Linux kernel's netfilter datapath; the .NET
service manages configuration and health only. Every 30 seconds the Relay
compares a single `iptables-save` ruleset snapshot with its last verified
snapshot instead of spawning separate `iptables -C` checks for every rule.
Packet/byte counters on chain declarations and timestamp comments are ignored;
rule order, policies, and actual rules remain part of the comparison. A route
rebuild establishes a new baseline immediately, and repeated identical PUTs
verify drift without rewriting the state file or flushing chains.
If the ruleset changes (including after UFW reload), it runs the original
full checks to restore missing managed rules. Route updates still apply
immediately. If `iptables-save` is absent or uses a different backend
(`legacy` vs `nf_tables`), the Relay falls back to the original full
checks. An alternative binary can be configured with
`Relay:IptablesSavePath`.

For standard installer-configured Tailnet HTTP, the Linux Relay package uses
a statically linked Rust control-plane executable. The existing service path,
API token, state file and managed netfilter chains stay unchanged. The package
also contains the optimized .NET implementation (workstation GC, moderate
memory conservation and one Kestrel I/O queue). Custom ASP.NET/Kestrel/TLS
hosting keeps using .NET automatically. Set `Relay__Implementation=dotnet`
in `/etc/gameservercontrol-relay.env` and restart the service to explicitly opt
out; `auto` is the default and is preserved on installer upgrades.

See [native Relay](src/GameServerControl.Relay.Native/README.md) for profiling
and compatibility details. CI measures both implementations with identical
control API traffic and fake firewall commands, and exercises the packaged
Relay against actual iptables in an isolated network namespace. The Linux
kernel still handles game packets directly.

## Multiple physical computers (Multi-Agent)

Each Windows/Linux Agent independently manages its own game servers and offers a local WebUI. The **Cloudflare Worker** hosts a central panel with an encrypted D1 computer registry and reaches each PC independently over HTTPS through a forwarding-only VPS Nginx or Caddy proxy and Tailscale. If PC1 is off, the dashboard still manages PC2. No `cloudflared` or main coordinator PC is required for this Cloudflare mode. The VPS **GameServerControl.Relay** stays separate and handles public game TCP/UDP ports only.

The existing **local Agent WebUI** can also coordinate remote Agents using its own encrypted `managed-hosts.json` registry; that local-only view depends on the PC hosting that WebUI.

See [Cloudflare remote management](docs/cloudflare-remote-management.md) for the deployment, D1, VPN and gateway setup, and [local Multi-Agent management](docs/multi-agent-management.md) for direct/local use.

## Web UI

The Web UI is the primary control surface. It supports:

- Create Server with curated per-game defaults
- background install jobs with persistent browser-side job history
- Discover / Add Existing
- Start / Stop / Restart
- SteamCMD server updates
- Optional **Auto-update on Start** and **Auto-update on Restart** per BareMetal Steam game (both off by default). The game must be stopped before SteamCMD runs. Updates do not create or require a backup; create one separately before updating if needed. A failed update blocks startup. Restart uses its own preference, not the Start preference.
- A prominently visible **Update** action beside Start / Stop / Restart. Clicking it opens **Maintenance → Updates**, where the **SteamCMD update console** streams incremental progress and the final error (including SteamCMD exit codes). The log is held only in bounded Agent memory and available only to an Admin; game updates are serialized with Start, Stop and Restart.
- The **Servers** dashboard (including **All computers**) uses full-width, stacked server rows instead of tile cards. Each row shows game, process state and resource usage with **Start**, **Stop**, **Restart**, **Update** and **Manage** controls. Quick actions are disabled when inappropriate or ReadOnly; All computers actions first select the target Agent. A missing Steam App ID disables Update.
- backups and restore
- schedules
- game-aware configuration
- game-aware capability filtering (for example, RCON is hidden when unsupported)
- live log console where the game exposes a usable log
- RCON/player management where GameServerControl has a supported handler
- mods, marketplace search and mod updates where supported
- **Task-oriented server administration**: Overview shows connection and health; Console & players handles runtime output and player actions; Configuration handles game settings, RCON, network and advanced options; Files & mods handles content; **Maintenance** separates **Updates**, **Backups** and **Schedule**. Manual Update, live SteamCMD output and Auto-update on Start/Restart are together under Updates; only recurring jobs are in Schedule. Saving game configuration does not restart the server; **Restart to apply** is offered explicitly on the game configuration page. Existing server deep links remain valid.
- **Overview public connection address**: when a game's VPS Relay is enabled, Overview displays the configured VPS public IP/hostname and mapped public game ports with Copy controls. The API's localhost/Tailscale address is never guessed to be a public game address. Relay health is not proof of game-port reachability.
- **Dragonwilds current settings**: configure **Owner Player ID** (from the game's Settings → My Player ID, not SteamID64), server name, default world name, optional `WorldPassword` (join password), and UDP game/beacon ports. `OwnerId` grants owner access; use the game's in-game administration interface to manage players. GSC does **not** require or restore `AdminPassword`. `AdministratorList` remains available as an **optional advanced field** (one Player ID per line), but recent guides do not confirm that editing it reliably grants permissions, and the game may rewrite it. Use the in-game Player List as owner for routine admin assignment. Existing legacy INI values and unknown keys are preserved; server files are never edited while the game is running.
  - Guides: [LogicServers owner access](https://my.logicservers.com/knowledgebase/659/How-to-become-owner-on-your-Dragonwilds-server.html) and [Jagex dedicated server guide](https://runescapedragonwilds.help.jagex.com/hc/en-gb/articles/45365343055249-Dedicated-Servers-How-to-Guide). Jagex's older guide still mentions the legacy AdminPassword feature; provider/game versions may differ, so do not automatically reinsert an INI key removed by the game.
- Public VPS relay configuration where configured
- API token management
- Agent update checks and Windows self-update

The Web UI reads the current authenticated identity from `/api/auth/me`. A `ReadOnly` token can inspect status, configuration, backups and supported live output, but mutation controls and interactive commands are disabled. The Agent remains the authorization authority even if a browser control is missed.

## Network diagnostics and operational alerts

On a game's **Settings > Network** page, select **Run diagnostics** to inspect
configured TCP/UDP listening sockets on the local Agent host and query the
configured VPS Relay API health endpoint. This is a passive host-side check:
it does **not** verify Windows Firewall acceptance, a public forwarding rule,
game-protocol readiness or client connectivity. For Hyper-V servers, guest
socket inspection is not available from the host Agent.

Existing per-server Discord webhook notifications now also warn when an enabled
public Relay fails two consecutive health/sync cycles (roughly one minute) or
when a running game's host volume drops to **5 GiB** free. Alerts are
deduplicated until recovery. Disk alerts reset only after free space reaches
**8 GiB**. No automatic server restart is triggered. No additional webhook
configuration is needed; the existing "only failures and unexpected stops"
setting still applies.

The most recent **60 generic operational events per server** survive Agent
restarts under `Agent:DataDir/diagnostics` (or the Agent content directory
when `Agent:DataDir` is not set). Diagnostic files use hashed server IDs and
never contain webhook URLs, tokens, passwords, game logs or command output.
In-progress operation state remains session-only. Historical CPU/RAM samples
are unchanged and remain in memory.

## Optional off-machine backup copies

GameServerControl supports an **opt-in, integrity-verified** backup mirror to an
already mounted network share or off-machine filesystem. No data is sent to an
external service unless you explicitly configure its destination. By default,
only the local backup location is used.

1. Mount a trusted SMB/NFS share (or another removable/off-machine volume) on
   the computer running the Agent. Ensure the Agent service account can create
   folders and write files there. Avoid links/junctions as destination roots.
   **After mounting**, create a text file named `.gsc-offsite-ready` at the
   share root. GSC refuses to copy if this marker disappears, preventing silent
   writes to the empty local directory when a network mount is disconnected.
2. Set `Agent:OffsiteBackupRoot` in the Agent configuration to the **absolute**
   mount directory. For example:
   ```json
   { "Agent": { "OffsiteBackupRoot": "/mnt/gsc-backups" } }
   ```
   Windows may use a dedicated UNC share path or a mounted volume.
3. Restart the Agent service after updating its configuration. Take a test
   backup and verify both the local and remote files and their metadata.

GSC streams the finished local ZIP and `.meta.json` to the offsite directory,
checks SHA-256, then publishes the completed files. It never overwrites a
different remote copy and it never mirrors partial/non-restorable backups.
If mirroring fails, the local backup remains intact and the operation reports
failure. Before update/restore operations, a mirror failure also prevents the
potentially destructive operation from starting.

The offsite directory is **not automatically pruned** with local backup
retention; this protects independent recovery history. Monitor remote disk
space and periodically perform a manual restore drill. Existing backup archive
size limits and local retention settings are unchanged. Hyper-V VM checkpoint
exports and native R2/S3 API uploads are not supported by this initial mirror.

## Minecraft servers (Java and Bedrock)

Minecraft is **not** installed through SteamCMD. Select **Create server** and choose one
of the dedicated Minecraft profiles. The installer uses the normal GSC asynchronous
installation view, with explicit port, edition, version and license acceptance.

| Profile | Distribution | Default protocol | Server-side extensions |
| --- | --- | --- | --- |
| Minecraft Java – Vanilla | Official Mojang release | TCP 25565 | Vanilla datapacks |
| Minecraft Java – Paper | PaperMC **stable** release | TCP 25565 | Paper plugins in `plugins/` |
| Minecraft Java – Fabric | Fabric loader | TCP 25565 | Fabric mods in `mods/` |
| Minecraft Bedrock – Official | Official Bedrock Dedicated Server | UDP 19132 | Behavior/resource packs |

- **Java runtime:** Install a compatible Java distribution on the game-server host first.
  Configure system-wide `JAVA_HOME` or `PATH` and restart the Agent service so its
  low-privilege Runner can launch that Java executable. The installer does not
  download a JRE or change your system Java installation.
- **Java EULA:** Explicit acceptance is required in the create-server form. Only then
  does GSC write `eula=true` to the new server's `eula.txt`.
- **Bedrock license:** Explicit acceptance is required. The official Bedrock binary
  supports Windows and Ubuntu Linux 22.04+; it does not require Java.
- **Version:** Leave blank for the latest Mojang Java release or an available
  stable Paper build. For Fabric, GSC uses a stable loader and launcher for the
  chosen Minecraft version. Bedrock currently uses the latest official stable
  download only.
- **Mod/plugin marketplace:** Paper and Fabric can browse Modrinth and install
  **compatible, version-pinned** JARs. Downloads are checked against the SHA-512
  published by Modrinth. Server-only plugins/mods need a restart to take effect;
  some Fabric mods also require installation on players' clients.
- **Bedrock add-ons:** Bedrock uses behavior/resource packs, not Java JARs.
  Stop the Bedrock server after its first start, open **Mods**, and upload a
  local `.mcpack` or `.mcaddon` file. GSC safely imports pack manifests,
  copies the pack files, and links them into the active world's behavior/resource
  pack JSON. Script modules are currently excluded. A server restart applies
  the change. You can also edit existing pack settings in **Files**. Cloudflare
  proxy upload limits may apply to large add-on bundles.
- **Worlds/backups:** Java backs up `world/`, `world_nether/`,
  `world_the_end/`; Bedrock backs up `worlds/`. If you change Java
  `level-name`, update the registered save directories to match.
- **Console:** The GSC server workspace uses the Minecraft stdin/stdout
  console; stopping Java/Bedrock sends `stop` first to save world data before a
  forced termination is considered.
- **Updates:** Minecraft does not use the SteamCMD update action. To change a
  server edition or Minecraft version, take a backup and use the official
  vendor's upgrade procedure. The automated in-place Minecraft updater,
  Forge/NeoForge installers and full modpack deployment remain future work.

All downloads use vendor/marketplace HTTPS origins only. GSC does not run arbitrary
installer scripts received from a public URL.

For interrupted installs, cancellation and registration recovery without
re-downloading Minecraft, see [Installation continuity and recovery](docs/installation-recovery.md).

Official documentation: [Minecraft Java server](https://www.minecraft.net/en-us/download/server),
[Bedrock Dedicated Server](https://www.minecraft.net/en-us/download/server/bedrock),
[PaperMC downloads](https://docs.papermc.io/misc/downloads-service/),
[Fabric server setup](https://fabricmc.net/use/server/).

## Game profiles

Per-game defaults and capabilities live in:

```text
src/GameServerControl.Shared/GameProfiles.cs
```

The Agent exposes these profiles through `/api/game-profiles`, and the Web UI consumes that API. This keeps install defaults, supported controls, paths and capabilities in one place instead of duplicating them in frontend code.

Examples of profile-controlled capabilities:

- managed configuration
- mods
- RCON
- player management
- live logs
- console type
- Hyper-V availability
- scheduled-task support
- default install/save/log paths
- whether the game is offered in the automatic installer

## API authentication

All `/api/*` endpoints require a bearer token. Tokens can have `Admin` or `ReadOnly` roles. State-changing operations require `Admin`; SignalR console input is also explicitly Admin-only.

Example:

```http
Authorization: Bearer <token>
```

Managed tokens created from the Tokens UI are shown in plaintext only when created. `tokens.json` stores a SHA-256 hash plus a short display prefix rather than a reusable bearer credential. Existing older plaintext managed-token records are migrated to the hashed format when loaded. The legacy bootstrap `Agent:ApiToken` in `appsettings.json` remains supported as an Admin token for backward compatibility.

Do not expose the Agent API directly to the public Internet. For remote administration use Tailscale or an authenticated reverse proxy such as Cloudflare Access.

The optional Relay API is also bearer-token protected and is intended to be reachable over Tailscale, not the public Internet.

### Cloudflare remote administration

Cloudflare remote administration is optional. Local/private Tailscale access continues to talk directly to the Agent and works independently of Cloudflare.

Recommended paths:

```text
Local / Tailscale:
Browser -> Agent Web UI -> Agent

Remote:
Browser -> Cloudflare Access -> Worker Web UI + encrypted D1 host registry
        -> authenticated VPS HTTPS gateway (Nginx or Caddy) -> Tailscale -> selected Agent
```

Follow [Cloudflare remote management](docs/cloudflare-remote-management.md) for the current GitHub Actions Variables, Secrets, D1 database, Access application and gateway configuration. No separate Windows tunnel installer is required.

Create two **dedicated managed Agent tokens per computer** (Admin and ReadOnly), rather than reusing the bootstrap Admin token. Register each computer and its two tokens in the Cloudflare panel; the Worker encrypts them in D1 and selects the credential for the particular computer and user's role.

To include verified Cloudflare human identities in Agent audit records, configure the actual dedicated managed token IDs under `Agent:CloudGateway:TrustedTokenIds`, for example:

```json
{
  "Agent": {
    "AuditRetentionDays": 90,
    "CloudGateway": {
      "TrustedTokenIds": "cloud-admin,cloud-readonly"
    }
  }
}
```

`ACCESS_ADMIN_EMAILS` is a comma/semicolon/newline-separated list of verified Cloudflare Access email identities that should receive the Worker-side `Admin` role. Matching is case-insensitive. Other authenticated Access users are mapped to `ReadOnly`. If the list is empty, the Worker fails closed for writes.

The Worker validates the Access JWT, selects the registered Agent token that matches the role, strips browser-supplied authorization/gateway identity headers and sends the private gateway shared key. The VPS proxy validates that key, strips it before forwarding and restricts destinations to configured Tailscale addresses. ReadOnly users can read status and subscribe to logs; state-changing operations remain Admin-only. Each Agent repeats role enforcement.

Protect the human-facing panel hostname with Cloudflare Access, keep the separate VPS HTTPS gateway authenticated, and never expose Agent port 5099 to the Internet. The public game-port Relay remains separate from the administration gateway.

Audit logs are written under the Agent audit directory (default `Logs/audit`) and retained for 90 days by default. The remote-user header is accepted only when the request is authenticated with an Agent token ID listed in `Agent:CloudGateway:TrustedTokenIds`; sending the same header with an ordinary token does not make it trusted cloud identity.

## Updates

The Agent checks GitHub Releases for a newer version. On Windows, an Admin user can start an update directly from the Web UI. The Agent launches an updater process outside its own install directory, returns the HTTP response, then the external updater replaces the verified Agent and Runner payloads as one update unit. Runner services that were active before the update are stopped for payload replacement and restarted afterward; a failed health/restart gate restores the previous Agent and Runner payloads together.

The Windows tray helper can also check GitHub Releases and launch the same updater. When the update starts from the tray, the tray exits so its executable can be replaced, then the non-elevated updater parent starts the new tray helper again after the elevated install finishes.

A manual fallback updater shortcut is also created by the Windows installer.

The Linux Relay can be updated by running the same verified Relay installation commands again. Its existing API token is preserved unless explicitly overridden.

## Development

Requirements:

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (for building from source only; not required for release installs)
  - Ubuntu 24.04: `sudo apt update && sudo apt install -y dotnet-sdk-10.0`
  - Other Linux distributions: [official .NET installation instructions](https://learn.microsoft.com/dotnet/core/install/linux)
  - Windows: [download .NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Node.js only for Web UI JavaScript syntax validation in CI

Build:

```bash
dotnet restore
dotnet build -c Release
```

Run Agent locally:

```bash
dotnet run --project src/GameServerControl.Agent
```

Default bind:

```text
http://127.0.0.1:5099
```

## Release layout

Current releases contain the Agent/Web application, the optional Linux VPS Relay, and Windows releases additionally contain the low-privilege Runner payload and tray helper:

```text
GameServerControl-Agent-windows.zip
GameServerControl-Runner-windows.zip
GameServerControl-Tray-windows.zip
GameServerControl-Agent-linux.tar.gz
GameServerControl-Relay-linux.tar.gz
GameServerControl-Install-Windows.ps1
GameServerControl-Install-Linux.sh
GameServerControl-Install-Relay.sh
SHA256SUMS
```

The former WPF desktop client remains retired; browser control is the supported administration UI. The tray helper is intentionally limited to local quick actions and does not duplicate the Web UI.

## License

MIT. See `LICENSE`.

### Permanent server deletion (optional)

Removing a server registration keeps game files. To explicitly enable permanent file deletion, set `Agent:PermanentDeleteRoot` to a dedicated absolute parent directory containing game-server folders (for example `/srv/gameservers` on Linux). Restart the Agent after changing the setting. The server directory must be a strict child of this root; overlapping server folders, protected paths and symbolic links are rejected. Only Admin access is permitted. Keep independent backups and do not point this setting at a general system or data directory.

### Interrupted permanent deletion

An interrupted complete-delete operation leaves a recovery receipt. Retrying may finish metadata cleanup only when the exact original identity matches and the folder is verifiably absent. If the folder exists again, its identity changed, or absence cannot be verified, the API returns `delete_recovery_conflict` without deleting files. Editing the definition does not clear the receipt. Inspect the folder; use ordinary unregister (keep files) and register the recovered server explicitly if needed.
