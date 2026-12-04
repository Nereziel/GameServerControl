#!/usr/bin/env bash
# GameServerControl — Linux installer / updater for self-contained release tarballs.
#
# Run as root (or via sudo):
#   curl -fsSL https://raw.githubusercontent.com/Nereziel/GameServerControl/main/deploy/linux/install-from-release.sh | sudo bash
#
# Override env vars:
#   GSC_REPO       — owner/name (default: Nereziel/GameServerControl)
#   GSC_INSTALL    — install dir (default: /opt/gameservercontrol/agent)
#   GSC_USER       — service user (default: gsc)
#   GSC_VERSION    — pin a tag like v1.0.8 (default: latest)

set -euo pipefail
umask 077

REPO="${GSC_REPO:-Nereziel/GameServerControl}"
INSTALL_DIR="${GSC_INSTALL:-/opt/gameservercontrol/agent}"
PREVIOUS_DIR="${INSTALL_DIR}.previous"
SERVICE_USER="${GSC_USER:-gsc}"
VERSION="${GSC_VERSION:-}"
UNIT_NAME="gameservercontrol-agent.service"
HAD_PREVIOUS=0
WAS_RUNNING=0
STOP_REQUESTED=0
UNIT_REPLACED=0
HAD_LOCAL_UNIT=0
START_ATTEMPTED=0
INSTALL_COMMITTED=0
UNIT_TARGET="/etc/systemd/system/$UNIT_NAME"
UPDATE_HEALTH_TOKEN_FILE="$INSTALL_DIR/.update-health-token"
UPDATE_HEALTH_TOKEN=""

RED='\033[0;31m'; GREEN='\033[0;32m'; YELLOW='\033[1;33m'; CYAN='\033[0;36m'; GRAY='\033[0;90m'; NC='\033[0m'
step()  { echo -e "\n${CYAN}==>${NC} $*"; }
ok()    { echo -e "    ${GREEN}OK:${NC} $*"; }
skip()  { echo -e "    ${GRAY}-- $*${NC}"; }
warn()  { echo -e "    ${YELLOW}!! $*${NC}"; }
fail()  { echo -e "\n${RED}ERROR:${NC} $*\n"; exit 1; }

verify_release_checksum() {
    local manifest="$1" asset="$2" archive="$3"
    local expected_sha actual_sha
    expected_sha="$(awk -v target="$asset" '$2 == target && length($1) == 64 && $1 ~ /^[a-fA-F0-9]+$/ { print $1 }' "$manifest")"
    [[ "$expected_sha" =~ ^[a-fA-F0-9]{64}$ ]] || return 1
    actual_sha="$(sha256sum -- "$archive" | awk '{ print $1 }')"
    [[ "${actual_sha,,}" == "${expected_sha,,}" ]]
}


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

# Restore an old payload without recursively deleting a partially installed one.
# Both directory moves are on the same filesystem and fail if the target exists.
restore_previous_agent_payload() {
    local current="$1" previous="$2" failed="$3"
    [[ -d "$previous" && ! -L "$previous" && ! -e "$failed" && ! -L "$failed" ]] || return 1
    if [[ -e "$current" || -L "$current" ]]; then
        [[ -d "$current" && ! -L "$current" ]] || return 1
        mv -T -- "$current" "$failed" || return 1
    fi
    mv -T -- "$previous" "$current"
}

rollback_failed_agent_upgrade() {
    # Never rename payloads while systemd may still have the candidate running.
    if [[ $HAD_PREVIOUS -eq 1 || $START_ATTEMPTED -eq 1 || $UNIT_REPLACED -eq 1 ]]; then
        if [[ $START_ATTEMPTED -eq 1 || $WAS_RUNNING -eq 1 || $UNIT_REPLACED -eq 1 ]]; then
            systemctl stop "$UNIT_NAME" || return 1
        fi
    fi
    if [[ $HAD_PREVIOUS -eq 1 ]]; then
        local failed="$INSTALL_DIR.failed-$(date -u +%Y%m%dT%H%M%SZ)-$$"
        restore_previous_agent_payload "$INSTALL_DIR" "$PREVIOUS_DIR" "$failed" || return 1
        warn "Previous Agent payload restored. Any failed candidate is retained at $failed."
    fi
    if [[ $UNIT_REPLACED -eq 1 ]]; then
        if [[ $HAD_LOCAL_UNIT -eq 1 ]]; then
            install -m 644 -- "$tmp_dir/previous.service" "$UNIT_TARGET" || return 1
        elif [[ $HAD_PREVIOUS -eq 1 ]]; then
            rm -f -- "$UNIT_TARGET" || return 1
        fi
        systemctl daemon-reload || return 1
    fi
    if [[ $WAS_RUNNING -eq 1 && $STOP_REQUESTED -eq 1 ]]; then
        systemctl start "$UNIT_NAME" || return 1
        systemctl is-active --quiet "$UNIT_NAME" || return 1
        ok "The previously running service was restarted (verify its health separately)."
    fi
    return 0
}

echo "GameServerControl installer (Linux)"
echo "-----------------------------------"
echo "Repository: $REPO"

[[ $EUID -eq 0 ]] || fail "Run as root (sudo)."
command -v flock >/dev/null 2>&1 || fail "flock is required for exclusive Agent updates."
# This lock is global to the fixed service name, not the configurable path.
exec 9>/run/gameservercontrol-agent-install.lock
flock -n 9 || fail "Another Agent installation/update is already running."
[[ "$INSTALL_DIR" == /* && "$INSTALL_DIR" != / && "$INSTALL_DIR" != */ && ! -L "$INSTALL_DIR" ]] ||
    fail "GSC_INSTALL must be an absolute real Agent directory without a trailing slash."
[[ ! -e "$PREVIOUS_DIR" && ! -L "$PREVIOUS_DIR" ]] ||
    fail "An unresolved previous Agent payload exists at $PREVIOUS_DIR. Inspect/recover it before retrying; it will not be deleted."
if [[ -e "$INSTALL_DIR" ]]; then
    [[ -d "$INSTALL_DIR" ]] || fail "Agent install path is not a directory."
    if [[ ! -f "$INSTALL_DIR/GameServerControl.Agent" ]] && [[ -n "$(ls -A -- "$INSTALL_DIR")" ]]; then
        fail "Existing Agent directory has no Agent executable. Inspect its contents before retrying."
    fi
fi

step "Checking prerequisites"
for tool in curl tar sha256sum systemctl grep awk od tr hostname; do
    command -v "$tool" >/dev/null 2>&1 || fail "$tool not found in PATH."
done
ok "curl, tar, systemctl all present."
ok "Self-contained release — system .NET runtime is not required."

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
                if [[ "$health_ok" == "true" && "$health_version" == "$expected_version" && "$process_id" =~ ^[1-9][0-9]*$ ]]; then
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

step "Resolving release from GitHub"
if [[ -n "$VERSION" ]]; then
    api_url="https://api.github.com/repos/$REPO/releases/tags/$VERSION"
else
    api_url="https://api.github.com/repos/$REPO/releases/latest"
fi
release_json="$(curl -fsSL -H "User-Agent: gsc-installer" "$api_url")"
tag="$(echo "$release_json" | grep -oP '"tag_name":\s*"\K[^"]+' | head -1)"
[[ -n "$tag" ]] || fail "Could not resolve release tag."
ok "Tag: $tag"

tar_url="$(echo "$release_json" | grep -oP '"browser_download_url":\s*"\Khttps://[^"]+GameServerControl-Agent-linux\.tar\.gz' | head -1)"
[[ -n "$tar_url" ]] || fail "Release $tag is missing GameServerControl-Agent-linux.tar.gz."

step "Downloading agent tarball"
tmp_dir="$(mktemp -d)"
cleanup() {
    local code=$?
    trap - EXIT
    set +e
    if [[ -n "$UPDATE_HEALTH_TOKEN" ]]; then
        rm -f -- "$UPDATE_HEALTH_TOKEN_FILE" 2>/dev/null || true
        UPDATE_HEALTH_TOKEN=""
    fi
    if [[ $code -ne 0 && $INSTALL_COMMITTED -eq 0 ]]; then
        if [[ $STOP_REQUESTED -eq 1 || $HAD_PREVIOUS -eq 1 || $UNIT_REPLACED -eq 1 || $START_ATTEMPTED -eq 1 ]]; then
            if ! rollback_failed_agent_upgrade; then
                warn "Automatic rollback could not finish. Inspect the Agent, .previous and .failed-* directories and the service before retrying."
                if [[ $HAD_LOCAL_UNIT -eq 1 && -f "$tmp_dir/previous.service" ]]; then
                    warn "Previous unit backup retained in $tmp_dir/previous.service."
                    exit "$code"
                fi
            fi
        fi
    fi
    rm -rf -- "$tmp_dir"
    exit "$code"
}
trap cleanup EXIT
curl -fsSL "$tar_url" -o "$tmp_dir/agent.tar.gz"
checksums_url="$(echo "$release_json" | grep -oP '"browser_download_url":\s*"\Khttps://[^"]+/SHA256SUMS' | head -1)"
[[ -n "$checksums_url" ]] || fail "Release $tag has no SHA256SUMS asset."
curl -fsSL "$checksums_url" -o "$tmp_dir/SHA256SUMS"
verify_release_checksum "$tmp_dir/SHA256SUMS" "GameServerControl-Agent-linux.tar.gz" "$tmp_dir/agent.tar.gz" ||
    fail "Agent archive SHA-256 verification failed (missing, ambiguous or mismatched digest). Existing service was not modified."
ok "Downloaded Agent verified against release SHA256SUMS."

# Preserve the exact installed unit before replacing it. Refuse unusual
# symlinked overrides rather than overwriting their target.
if [[ -e "$UNIT_TARGET" || -L "$UNIT_TARGET" ]]; then
    [[ -f "$UNIT_TARGET" && ! -L "$UNIT_TARGET" ]] || fail "Existing systemd unit is not a regular file."
    cp -- "$UNIT_TARGET" "$tmp_dir/previous.service"
    HAD_LOCAL_UNIT=1
fi

# Stop pending/restarting services as well as running ones before moving
# the executable. A service that was not running is not started on rollback.
prior_state="$(systemctl show "$UNIT_NAME" --property=ActiveState --value)" ||
    fail "Could not inspect the existing service state."
case "$prior_state" in
    active|activating|reloading) WAS_RUNNING=1 ;;
esac
if [[ "$prior_state" != inactive ]]; then
    STOP_REQUESTED=1
    step "Stopping existing $UNIT_NAME"
    systemctl stop "$UNIT_NAME"
    ok "Stopped."
fi

if [[ -d "$INSTALL_DIR" ]]; then
    step "Restricting existing Agent state before upgrade"
    chmod 700 "$INSTALL_DIR"
    for f in appsettings.json servers.json tokens.json public-relay.json managed-hosts.json managed-hosts.json.bak secret-protection.key appsettings.json.bak servers.json.bak; do
        [[ -f "$INSTALL_DIR/$f" ]] && chmod 600 "$INSTALL_DIR/$f"
    done
    ok "Existing Agent state permissions restricted."
fi

step "Installing into $INSTALL_DIR"
preserve_dir="$tmp_dir/preserved"
mkdir -p "$preserve_dir"
if [[ -d "$INSTALL_DIR" ]]; then
    preserve_agent_state "$INSTALL_DIR" "$preserve_dir" || fail "Could not preserve Agent state; existing installation was not replaced."
fi

# Rollback previous Agent payload: keep the complete old directory until the replacement service is healthy.
[[ ! -e "$PREVIOUS_DIR" && ! -L "$PREVIOUS_DIR" ]] ||
    fail "Previous payload appeared during upgrade; refusing to overwrite it."
if [[ -d "$INSTALL_DIR" ]] && [[ -f "$INSTALL_DIR/GameServerControl.Agent" ]]; then
    mv -T -- "$INSTALL_DIR" "$PREVIOUS_DIR"
    HAD_PREVIOUS=1
elif [[ -d "$INSTALL_DIR" ]]; then
    rmdir -- "$INSTALL_DIR"
fi
# A missing parent created by mkdir -p under umask 077 would be root-only,
# so the dedicated service account could not traverse to its own payload.
install_parent="$(dirname -- "$INSTALL_DIR")"
if [[ ! -e "$install_parent" ]]; then
    install -d -m 755 -- "$install_parent"
fi
mkdir -p "$INSTALL_DIR"
chmod 700 "$INSTALL_DIR"
tar -xzf "$tmp_dir/agent.tar.gz" -C "$INSTALL_DIR"

preserve_agent_state "$preserve_dir" "$INSTALL_DIR" || fail "Could not restore Agent state; inspect the previous installation."

if [[ ! -f "$INSTALL_DIR/appsettings.json" ]] && [[ -f "$INSTALL_DIR/appsettings.json.example" ]]; then
    cp "$INSTALL_DIR/appsettings.json.example" "$INSTALL_DIR/appsettings.json"
    ok "Wrote default appsettings.json."
fi
[[ -f "$INSTALL_DIR/appsettings.json" ]] || fail "Release is missing appsettings.json.example."
[[ -f "$INSTALL_DIR/servers.json" ]] || echo '{"Servers":[]}' > "$INSTALL_DIR/servers.json"
[[ -f "$INSTALL_DIR/GameServerControl.Agent" ]] || fail "Self-contained agent executable is missing."
chmod +x "$INSTALL_DIR/GameServerControl.Agent"
ok "Agent unpacked."

step "SteamCMD"
steamcmd_dir="$INSTALL_DIR/SteamCMD"
steamcmd_sh="$steamcmd_dir/steamcmd.sh"
if [[ ! -f "$steamcmd_sh" ]]; then
    mkdir -p "$steamcmd_dir"
    curl -fsSL https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz -o "$tmp_dir/steamcmd.tar.gz"
    tar -xzf "$tmp_dir/steamcmd.tar.gz" -C "$steamcmd_dir"
fi
[[ -f "$steamcmd_sh" ]] || fail "SteamCMD extraction completed but steamcmd.sh is missing."
chmod +x "$steamcmd_sh"
ln -sf "$steamcmd_sh" /usr/local/bin/steamcmd
ok "SteamCMD: $steamcmd_sh"

step "Service user '$SERVICE_USER'"
if ! id "$SERVICE_USER" >/dev/null 2>&1; then
    useradd --system --create-home --shell /usr/sbin/nologin "$SERVICE_USER"
    ok "Created."
else
    skip "Already exists."
fi
# The shipped hardened unit requires these paths to exist. Create only
# missing defaults; do not recursively reset ownership of installed games
# or backups on upgrades.
runuser -u "$SERVICE_USER" -- test -x "$install_parent" ||
    fail "Service account cannot traverse $install_parent. Existing ownership/permissions were not changed."

step "Preparing default game and backup roots"
if [[ ! -e /var/lib/gameservercontrol ]]; then
    install -d -m 755 -- /var/lib/gameservercontrol
fi
for managed_root in /srv/gameservers /var/lib/gameservercontrol/backups; do
    if [[ ! -e "$managed_root" ]]; then
        install -d -m 750 -o "$SERVICE_USER" -g "$(id -gn "$SERVICE_USER")" -- "$managed_root"
    fi
    [[ -d "$managed_root" ]] || fail "Managed root is not a directory: $managed_root"
    runuser -u "$SERVICE_USER" -- test -w "$managed_root" ||
        fail "Service account cannot write $managed_root. Existing ownership was not changed."
done

chown -R "$SERVICE_USER:$SERVICE_USER" "$INSTALL_DIR"
chmod 700 "$INSTALL_DIR"
for f in appsettings.json servers.json tokens.json public-relay.json managed-hosts.json managed-hosts.json.bak secret-protection.key; do
    [[ -f "$INSTALL_DIR/$f" ]] && chmod 600 "$INSTALL_DIR/$f"
done

step "Installing systemd unit"
unit_src="$INSTALL_DIR/$UNIT_NAME"
[[ -f "$unit_src" ]] || fail "Tarball missing $UNIT_NAME."
UNIT_REPLACED=1
install -m 644 -- "$unit_src" "$UNIT_TARGET"
systemctl daemon-reload
bind="$(grep -oP '"Bind"\s*:\s*"\K[^"]+' "$INSTALL_DIR/appsettings.json" | head -1 || true)"
health_url="$(local_health_url "${bind:-http://127.0.0.1:5099}")" || fail "Agent:Bind is not a supported local HTTP(S) URL: ${bind:-<empty>}"
expected_version="${tag#v}"
UPDATE_HEALTH_TOKEN="$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"
printf '%s' "$UPDATE_HEALTH_TOKEN" > "$UPDATE_HEALTH_TOKEN_FILE"
chown "$SERVICE_USER:$SERVICE_USER" "$UPDATE_HEALTH_TOKEN_FILE"
chmod 600 "$UPDATE_HEALTH_TOKEN_FILE"
skip "Prepared restricted health-only update credential."

START_ATTEMPTED=1
systemctl start "$UNIT_NAME" || true
if ! wait_for_agent_health "$health_url" "$UPDATE_HEALTH_TOKEN" "$expected_version"; then
    fail "New Agent failed authenticated health/version stability checks."
fi
rm -f -- "$UPDATE_HEALTH_TOKEN_FILE"
UPDATE_HEALTH_TOKEN=""
INSTALL_COMMITTED=1
ok "$UNIT_NAME passed authenticated health/version checks for $expected_version with a stable process."
systemctl enable "$UNIT_NAME" >/dev/null 2>&1 || warn "Agent is healthy but enabling automatic startup failed."
if [[ $HAD_PREVIOUS -eq 1 ]]; then
    if rm -rf -- "$PREVIOUS_DIR"; then
        skip "Removed previous Agent payload after authenticated health verification."
    else
        warn "Agent is healthy but previous-payload cleanup failed: $PREVIOUS_DIR"
    fi
fi

step "Secret state"
ok "API credentials and the Linux secret-protection key remain only in restricted local state files; plaintext tokens are not printed to service or installer stdout."

echo ""
echo "Installed $tag."
echo "  Service: systemctl status $UNIT_NAME"
echo "  Logs:    journalctl -u $UNIT_NAME -f"
echo "  Web UI:  http://<this-host>:5099/"
echo "  Config:  $INSTALL_DIR/appsettings.json"
echo ""
