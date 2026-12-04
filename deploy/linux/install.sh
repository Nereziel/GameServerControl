#!/usr/bin/env bash
# GameServerControl Agent — Linux installer.
#
# Builds + installs the agent under /opt/gameservercontrol/agent and registers
# a systemd unit. Designed to run on Debian/Ubuntu and Fedora/RHEL-likes.
# Requires sudo for systemd integration + user creation.

set -euo pipefail
umask 077

INSTALL_DIR="${INSTALL_DIR:-/opt/gameservercontrol/agent}"
SERVICE_USER="${SERVICE_USER:-gsc}"
GAME_ROOT="${GAME_ROOT:-/srv/gameservers}"
BACKUP_ROOT="${BACKUP_ROOT:-/var/lib/gameservercontrol/backups}"
UNIT_NAME="gameservercontrol-agent.service"
REPO_ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
PREVIOUS_DIR="$INSTALL_DIR.previous"
UNIT_TARGET="/etc/systemd/system/$UNIT_NAME"

fail() { echo "ERROR: $*" >&2; exit 1; }
warn() { echo "WARNING: $*" >&2; }

[[ $EUID -eq 0 ]] || fail "Run as root (sudo)."
for tool in dotnet curl flock systemctl grep awk od tr hostname runuser; do
    command -v "$tool" >/dev/null 2>&1 || fail "$tool not found in PATH."
done
dotnet --list-sdks | grep -E '^10\.0\.' >/dev/null || fail "Install the .NET 10 SDK first."

# Use the same lock as the self-contained release installer.
exec 9>/run/gameservercontrol-agent-install.lock
flock -n 9 || fail "Another Agent installation/update is already running."
[[ "$INSTALL_DIR" == /* && "$INSTALL_DIR" != / && "$INSTALL_DIR" != */ && ! -L "$INSTALL_DIR" ]] ||
    fail "INSTALL_DIR must be an absolute real Agent directory without a trailing slash."
[[ ! -e "$PREVIOUS_DIR" && ! -L "$PREVIOUS_DIR" ]] ||
    fail "An unresolved previous Agent payload exists at $PREVIOUS_DIR. Inspect/recover it before retrying."
if [[ -e "$INSTALL_DIR" ]]; then
    [[ -d "$INSTALL_DIR" && -f "$INSTALL_DIR/GameServerControl.Agent" ]] ||
        fail "Existing install path is not a complete Agent installation. Inspect it before retrying."
fi
install_parent="$(dirname -- "$INSTALL_DIR")"
if [[ ! -e "$install_parent" ]]; then
    install -d -m 755 -- "$install_parent"
fi
[[ -d "$install_parent" ]] || fail "Invalid install parent."

# Private, unique staging paths. Put the candidate beside the live payload
# so the cutover/rollback is a same-filesystem directory rename.
tmp_dir="$(mktemp -d)"
stage=""
HAD_PREVIOUS=0
WAS_RUNNING=0
STOP_REQUESTED=0
UNIT_REPLACED=0
HAD_LOCAL_UNIT=0
START_ATTEMPTED=0
INSTALL_COMMITTED=0
UPDATE_HEALTH_TOKEN=""
UPDATE_HEALTH_TOKEN_FILE="$INSTALL_DIR/.update-health-token"

# Preserve only committed Agent state. Refuse links/special files instead of
# following paths out of the Agent directory while running as root.
preserve_agent_state() {
    local source="$1" destination="$2" name path target dir pattern part
    local -a parts
    [[ -d "$source" && ! -L "$source" && -d "$destination" && ! -L "$destination" ]] || {
        echo "Agent state copy requires real source and destination directories." >&2; return 1;
    }
    for name in appsettings.json appsettings.json.bak servers.json servers.json.bak tokens.json tokens.json.bak public-relay.json public-relay.json.bak managed-hosts.json managed-hosts.json.bak remembered-browsers.json remembered-browsers.json.bak secret-protection.key agent.pfx install-jobs.json install-jobs.json.bak; do
        path="$source/$name"
        [[ -e "$path" || -L "$path" ]] || continue
        [[ -f "$path" && ! -L "$path" ]] || { echo "Invalid Agent state file: $path" >&2; return 1; }
        target="$destination/$name"
        [[ ! -L "$target" && ( ! -e "$target" || -f "$target" ) ]] || {
            echo "Invalid state destination: $target" >&2; return 1;
        }
        install -m 600 -- "$path" "$target" || return 1
    done
    for dir in diagnostics pending-deletions Logs/audit; do
        pattern='*.json'
        [[ "$dir" != Logs/audit ]] || pattern='audit-*.jsonl'
        path="$source"
        target="$destination"
        IFS=/ read -r -a parts <<< "$dir"
        for part in "${parts[@]}"; do
            path="$path/$part"
            target="$target/$part"
            [[ -e "$path" || -L "$path" ]] || break
            [[ -d "$path" && ! -L "$path" ]] || { echo "Invalid Agent state directory: $path" >&2; return 1; }
            [[ ! -L "$target" && ( ! -e "$target" || -d "$target" ) ]] || {
                echo "Invalid state destination: $target" >&2; return 1;
            }
            mkdir -p -m 700 -- "$target" || return 1
        done
        [[ "$path" == "$source/$dir" && -d "$path" && ! -L "$path" ]] || continue
        for path in "$source/$dir/"$pattern; do
            [[ -e "$path" || -L "$path" ]] || continue
            [[ -f "$path" && ! -L "$path" ]] || { echo "Invalid Agent state file: $path" >&2; return 1; }
            name="$(basename -- "$path")"
            target="$destination/$dir/$name"
            [[ ! -L "$target" && ( ! -e "$target" || -f "$target" ) ]] || {
                echo "Invalid state destination: $target" >&2; return 1;
            }
            install -m 600 -- "$path" "$target" || return 1
        done
    done
    return 0
}

restore_previous_agent_payload() {
    local current="$1" previous="$2" failed="$3"
    [[ -d "$previous" && ! -L "$previous" && ! -e "$failed" && ! -L "$failed" ]] || return 1
    if [[ -e "$current" || -L "$current" ]]; then
        [[ -d "$current" && ! -L "$current" ]] || return 1
        mv -T -- "$current" "$failed" || return 1
    fi
    mv -T -- "$previous" "$current"
}

local_health_url() {
    local bind="${1:-http://127.0.0.1:5099}"
    if [[ "$bind" =~ ^(https?)://(\[[^]]+\]|[^/:]+)(:([0-9]+))?/?$ ]]; then
        local scheme="${BASH_REMATCH[1]}"
        local host="${BASH_REMATCH[2]}"
        local port="${BASH_REMATCH[4]}"
        case "$host" in
            '*'|'+'|'0.0.0.0'|'[::]')
                if [[ "$scheme" == "https" ]]; then host="$(hostname | tr '[:upper:]' '[:lower:]')"; else host='127.0.0.1'; fi
                ;;
        esac
        if [[ -n "$port" ]]; then printf '%s://%s:%s/api/health' "$scheme" "$host" "$port"; else printf '%s://%s/api/health' "$scheme" "$host"; fi
        return 0
    fi
    return 1
}

wait_for_agent_health() {
    local url="$1" token="$2" expected_version="$3"
    local deadline=$((SECONDS + 30))
    local consecutive_successes=0 stable_process_id=""
    while (( SECONDS < deadline )); do
        if systemctl is-active --quiet "$UNIT_NAME"; then
            local headers_file="$tmp_dir/health.headers" body_file="$tmp_dir/health.body"
            : > "$headers_file"; : > "$body_file"
            if curl -fsS --connect-timeout 2 --max-time 3 -D "$headers_file" -o "$body_file" -H "Authorization: Bearer $token" "$url" 2>/dev/null; then
                local health_ok health_version process_id
                health_ok="$(grep -oP '"ok"\s*:\s*\K(true|false)' "$body_file" | head -1 || true)"
                health_version="$(awk -F': *' 'tolower($1)=="x-gameservercontrol-version" {gsub("\r", "", $2); print $2; exit}' "$headers_file")"
                process_id="$(awk -F': *' 'tolower($1)=="x-gameservercontrol-pid" {gsub("\r", "", $2); print $2; exit}' "$headers_file")"
                if [[ "$health_ok" == "true" && "$health_version" == "$expected_version" && "$process_id" =~ ^[1-9][0-9]*$ && "$process_id" == "$(systemctl show "$UNIT_NAME" --property=MainPID --value)" ]]; then
                    if [[ "$stable_process_id" == "$process_id" ]]; then consecutive_successes=$((consecutive_successes + 1)); else stable_process_id="$process_id"; consecutive_successes=1; fi
                else
                    consecutive_successes=0; stable_process_id=""
                fi
            else
                consecutive_successes=0; stable_process_id=""
            fi
        else
            consecutive_successes=0; stable_process_id=""
        fi
        (( consecutive_successes >= 3 )) && return 0
        sleep 2
    done
    return 1
}

rollback() {
    if [[ $START_ATTEMPTED -eq 1 || $UNIT_REPLACED -eq 1 || $HAD_PREVIOUS -eq 1 ]]; then
        systemctl stop "$UNIT_NAME" || return 1
    fi
    if [[ $HAD_PREVIOUS -eq 1 ]]; then
        local failed="$INSTALL_DIR.failed-$(date -u +%Y%m%dT%H%M%SZ)-$$"
        restore_previous_agent_payload "$INSTALL_DIR" "$PREVIOUS_DIR" "$failed" || return 1
        warn "Previous Agent restored; any failed candidate retained at $failed."
    fi
    if [[ $UNIT_REPLACED -eq 1 ]]; then
        if [[ $HAD_LOCAL_UNIT -eq 1 ]]; then
            install -m 644 -- "$tmp_dir/previous.service" "$UNIT_TARGET" || return 1
        else
            rm -f -- "$UNIT_TARGET" || return 1
        fi
        systemctl daemon-reload || return 1
    fi
    if [[ $WAS_RUNNING -eq 1 && $STOP_REQUESTED -eq 1 ]]; then
        systemctl start "$UNIT_NAME" || return 1
        systemctl is-active --quiet "$UNIT_NAME" || return 1
    fi
}
cleanup() {
    local rc=$?
    trap - EXIT
    set +e
    if [[ -n "$UPDATE_HEALTH_TOKEN" && -n "$UPDATE_HEALTH_TOKEN_FILE" ]]; then
        rm -f -- "$UPDATE_HEALTH_TOKEN_FILE" 2>/dev/null
    fi
    if [[ $rc -ne 0 && $INSTALL_COMMITTED -eq 0 ]]; then
        if [[ $STOP_REQUESTED -eq 1 || $HAD_PREVIOUS -eq 1 || $UNIT_REPLACED -eq 1 || $START_ATTEMPTED -eq 1 ]]; then
            if ! rollback; then
                warn "Rollback incomplete. Preserve $INSTALL_DIR, $PREVIOUS_DIR, any .failed-* directories, and $tmp_dir; inspect before retrying."
                [[ -z "$stage" ]] || warn "Staged payload retained at $stage."
                exit "$rc"
            fi
        fi
    fi
    if [[ -n "$stage" ]]; then rm -rf -- "$stage"; fi
    rm -rf -- "$tmp_dir"
    exit "$rc"
}
trap cleanup EXIT

echo "=== GameServerControl Agent — source installation ==="
cd "$REPO_ROOT"
expected_version="$(dotnet msbuild src/GameServerControl.Agent -nologo -getProperty:Version)"
[[ "$expected_version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]] ||
    fail "Could not resolve a stable source-build version."
stage="$(mktemp -d "$INSTALL_DIR.staged-XXXXXXXX")"
dotnet publish src/GameServerControl.Agent -c Release -r linux-x64 --self-contained false \
    -p:IncludeSourceRevisionInInformationalVersion=false -o "$stage"
[[ -f "$stage/GameServerControl.Agent" && ! -L "$stage/GameServerControl.Agent" ]] ||
    fail "Source publish did not produce the Agent executable."
chmod +x "$stage/GameServerControl.Agent"
[[ -f "$stage/appsettings.json.example" ]] || fail "Source publish is missing the configuration template."

if ! id "$SERVICE_USER" >/dev/null 2>&1; then
    useradd --system --create-home --shell /usr/sbin/nologin "$SERVICE_USER"
fi
runuser -u "$SERVICE_USER" -- test -x "$install_parent" ||
    fail "Service user cannot traverse the install parent. Existing permissions were not changed."

# Create missing managed roots without recursively re-owning existing games
# or backups, which may contain deliberately restricted files.
for managed_root in "$GAME_ROOT" "$BACKUP_ROOT"; do
    parent="$(dirname -- "$managed_root")"
    if [[ ! -e "$parent" ]]; then install -d -m 755 -- "$parent"; fi
    if [[ ! -e "$managed_root" ]]; then
        install -d -m 750 -o "$SERVICE_USER" -g "$(id -gn "$SERVICE_USER")" -- "$managed_root"
    fi
    [[ -d "$managed_root" ]] || fail "Managed root is not a directory: $managed_root"
    runuser -u "$SERVICE_USER" -- test -w "$managed_root" ||
        fail "Service user cannot write $managed_root. Existing ownership was not changed."
done

if [[ -e "$UNIT_TARGET" || -L "$UNIT_TARGET" ]]; then
    [[ -f "$UNIT_TARGET" && ! -L "$UNIT_TARGET" ]] || fail "Existing systemd unit is not a regular file."
    cp -- "$UNIT_TARGET" "$tmp_dir/previous.service"
    HAD_LOCAL_UNIT=1
fi

prior_state="$(systemctl show "$UNIT_NAME" --property=ActiveState --value)" ||
    fail "Could not inspect service state."
case "$prior_state" in active|activating|reloading) WAS_RUNNING=1 ;; esac
if [[ "$prior_state" != inactive ]]; then
    STOP_REQUESTED=1
    systemctl stop "$UNIT_NAME"
fi

# All state is copied to the private candidate while the old directory is
# still intact. A failed copy cannot destroy the prior encryption key.
if [[ -d "$INSTALL_DIR" ]]; then
    chmod 700 "$INSTALL_DIR"
    preserve_agent_state "$INSTALL_DIR" "$stage" || fail "Could not copy existing Agent state."
fi
if [[ ! -f "$stage/appsettings.json" ]]; then
    cp -- "$stage/appsettings.json.example" "$stage/appsettings.json"
fi
[[ -f "$stage/servers.json" ]] || printf '%s\n' '{"Servers":[]}' > "$stage/servers.json"
chown -R "$SERVICE_USER:$(id -gn "$SERVICE_USER")" "$stage"
chmod 700 "$stage"
for f in appsettings.json servers.json tokens.json public-relay.json managed-hosts.json managed-hosts.json.bak secret-protection.key; do
    if [[ -f "$stage/$f" ]]; then chmod 600 "$stage/$f"; fi
done

# Preserve the complete previous directory until the actual service is
# healthy. Refuse to overwrite any unresolved earlier rollback.
[[ ! -e "$PREVIOUS_DIR" && ! -L "$PREVIOUS_DIR" ]] || fail "Previous payload appeared during upgrade."
if [[ -d "$INSTALL_DIR" ]]; then
    mv -T -- "$INSTALL_DIR" "$PREVIOUS_DIR"
    HAD_PREVIOUS=1
fi
mv -T -- "$stage" "$INSTALL_DIR"
stage=""
chmod 700 "$INSTALL_DIR"

UNIT_REPLACED=1
install -m 644 -- "$REPO_ROOT/deploy/linux/$UNIT_NAME" "$UNIT_TARGET"
if [[ "$INSTALL_DIR" != /opt/gameservercontrol/agent || "$SERVICE_USER" != gsc || "$GAME_ROOT" != /srv/gameservers || "$BACKUP_ROOT" != /var/lib/gameservercontrol/backups ]]; then
    warn "Custom paths or identity selected. A matching systemd override is required for WorkingDirectory, ExecStart, User/Group, ReadWritePaths and BackupRoot."
fi
systemctl daemon-reload
bind="$(grep -oP '"Bind"\s*:\s*"\K[^"]+' "$INSTALL_DIR/appsettings.json" | head -1 || true)"
health_url="$(local_health_url "$bind")" || fail "Agent:Bind is not a supported health URL."
UPDATE_HEALTH_TOKEN="$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"
printf '%s' "$UPDATE_HEALTH_TOKEN" > "$UPDATE_HEALTH_TOKEN_FILE"
chown "$SERVICE_USER:$(id -gn "$SERVICE_USER")" "$UPDATE_HEALTH_TOKEN_FILE"
chmod 600 "$UPDATE_HEALTH_TOKEN_FILE"

START_ATTEMPTED=1
systemctl start "$UNIT_NAME" || true
wait_for_agent_health "$health_url" "$UPDATE_HEALTH_TOKEN" "$expected_version" ||
    fail "Source-built Agent failed authenticated health/version/process verification."
rm -f -- "$UPDATE_HEALTH_TOKEN_FILE"
UPDATE_HEALTH_TOKEN=""
INSTALL_COMMITTED=1
systemctl enable "$UNIT_NAME" >/dev/null 2>&1 || warn "Agent is healthy but enabling startup failed."
if [[ $HAD_PREVIOUS -eq 1 ]]; then
    rm -rf -- "$PREVIOUS_DIR" || warn "Healthy update committed, but previous payload cleanup failed."
fi
echo "Installed source-built Agent $expected_version."
echo "Service status: systemctl status $UNIT_NAME"
echo "Logs:           journalctl -u $UNIT_NAME -f"
echo "Edit config:    $INSTALL_DIR/appsettings.json"
