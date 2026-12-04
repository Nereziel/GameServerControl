#!/usr/bin/env bash
# Full installer rehearsal, exclusively in a clean GitHub-hosted Linux VM.
# Only network downloads are replaced by local deterministic fixtures. The
# production script, its checksum checks, user, paths, services and rollback
# all execute normally. No release, game server or actual SteamCMD is installed.
set -euo pipefail
umask 077

[[ "$EUID" == 0 && "${GITHUB_ACTIONS:-}" == true && "${RUNNER_ENVIRONMENT:-}" == github-hosted ]] ||
    { echo "Refusing full installer test outside a root GitHub-hosted CI VM." >&2; exit 1; }
repo_root="$(cd "$(dirname "$0")/.." && pwd)"
payload="$(realpath -- "$1")"
version="$2"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
[[ -f "$payload/GameServerControl.Agent" && -f "$payload/appsettings.json.example" ]]
active=/opt/gameservercontrol/agent
unit=gameservercontrol-agent.service
unit_path=/etc/systemd/system/$unit
games=/srv/gameservers
backups=/var/lib/gameservercontrol
for path in /opt/gameservercontrol "$games" "$backups" "$unit_path" /usr/local/bin/steamcmd; do
    [[ ! -e "$path" && ! -L "$path" ]] || { echo "Fixture path already exists: $path" >&2; exit 1; }
done
if id gsc >/dev/null 2>&1 || systemctl cat "$unit" >/dev/null 2>&1; then
    echo "Fixture service/account already exists." >&2; exit 1
fi

scratch="$(mktemp -d)"
cleanup() {
    local rc=$?
    trap - EXIT
    set +e
    if [[ $rc -ne 0 ]]; then
        systemctl show "$unit" -p ActiveState -p SubState -p Result -p MainPID
        # The Agent never logs bearer credentials; avoid dumping its state or
        # HTTP bodies. Show only service lifecycle and exception summaries.
        journalctl -u "$unit" -n 100 --no-pager -o cat |
            grep -Ei '^(Started|Stopped|Stopping|Unhandled exception|[[:space:]]*--->|.*Failed with result)' |
            sed -E 's/enc:v1:[A-Za-z0-9:+/=_-]+/[redacted]/g' >&2
    fi
    systemctl disable --now "$unit" >/dev/null 2>&1
    rm -f -- "$unit_path" /usr/local/bin/steamcmd
    systemctl daemon-reload
    systemctl reset-failed "$unit" >/dev/null 2>&1
    if id gsc >/dev/null 2>&1; then userdel -r gsc >/dev/null 2>&1; fi
    rm -rf -- /opt/gameservercontrol "$games" "$backups" "$scratch"
    exit "$rc"
}
trap cleanup EXIT

mkdir -p "$scratch/payload" "$scratch/steam" "$scratch/bin" "$scratch/feed/good" "$scratch/feed/early" "$scratch/feed/wrong"
cp -a -- "$payload/." "$scratch/payload/"
cp -- "$repo_root/deploy/linux/$unit" "$scratch/payload/$unit"
chmod +x "$scratch/payload/GameServerControl.Agent"
bootstrap="$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')"
# Use a synthetic credential and otherwise the actual package defaults.
jq --arg token "$bootstrap" \
    '.Agent.ApiToken=$token | .Agent.Bind="http://127.0.0.1:5099" | .Agent.BindHttps="" | .Agent.BindTailscale="" | .Agent.PublicRelay.Url="" | .Agent.PublicRelay.ApiToken=""' \
    "$scratch/payload/appsettings.json.example" > "$scratch/example.json"
mv -- "$scratch/example.json" "$scratch/payload/appsettings.json.example"
asset=GameServerControl-Agent-linux.tar.gz
tar -czf "$scratch/feed/good/$asset" -C "$scratch/payload" .
cp -- "$scratch/feed/good/$asset" "$scratch/feed/wrong/$asset"
# Integrity-valid but incomplete package: fail after the previous payload
# was moved, before any candidate service can start.
tar -czf "$scratch/feed/early/$asset" -C "$scratch/payload" appsettings.json.example
printf '#!/bin/sh\nexit 0\n' > "$scratch/steam/steamcmd.sh"
tar -czf "$scratch/steamcmd.tar.gz" -C "$scratch/steam" .
for mode in good early wrong; do
    tag="v$version"
    [[ "$mode" != wrong ]] || tag=v9999.9999.9999
    (
        cd "$scratch/feed/$mode"
        sha256sum "$asset" > SHA256SUMS
        jq -n --arg tag "$tag" --arg asset "$asset" \
            '{tag_name:$tag,assets:[{name:$asset,browser_download_url:("https://gsc-fixture.invalid/"+$asset)},{name:"SHA256SUMS",browser_download_url:"https://gsc-fixture.invalid/SHA256SUMS"}]}' > release.json
    )
done

# Intercept only the installer's known download URLs. Health checks still go
# through the real curl to the actual Agent on localhost.
cat > "$scratch/bin/curl" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
url="" out=""
args=("$@")
while (($#)); do
    case "$1" in
        -o) out="$2"; shift 2 ;;
        -H|-D|--connect-timeout|--max-time) shift 2 ;;
        https://*|http://*) url="$1"; shift ;;
        *) shift ;;
    esac
done
case "$url" in
    https://api.github.com/repos/Nereziel/GameServerControl/releases/tags/*)
        cat "$GSC_FIXTURE_FEED/release.json" ;;
    https://gsc-fixture.invalid/GameServerControl-Agent-linux.tar.gz|https://gsc-fixture.invalid/SHA256SUMS)
        [[ -n "$out" ]]; cp -- "$GSC_FIXTURE_FEED/${url##*/}" "$out" ;;
    https://steamcdn-a.akamaihd.net/client/installer/steamcmd_linux.tar.gz)
        [[ -n "$out" ]]; cp -- "$GSC_FIXTURE_STEAM" "$out" ;;
    http://127.0.0.1:5099/api/health)
        exec /usr/bin/curl "${args[@]}" ;;
    *) echo "Unexpected fixture download URL" >&2; exit 1 ;;
esac
SH
chmod 700 "$scratch/bin/curl"

run_install() {
    local mode="$1" tag="v$version"
    [[ "$mode" != wrong ]] || tag=v9999.9999.9999
    env PATH="$scratch/bin:$PATH" GSC_FIXTURE_FEED="$scratch/feed/$mode" \
        GSC_FIXTURE_STEAM="$scratch/steamcmd.tar.gz" GSC_REPO=Nereziel/GameServerControl \
        GSC_INSTALL="$active" GSC_USER=gsc GSC_VERSION="$tag" \
        bash "$repo_root/deploy/linux/install-from-release.sh"
}

probe() {
    local credential="$1" endpoint="$2"
    /usr/bin/curl -fsS --max-time 5 -H "Authorization: Bearer $credential" \
        "http://127.0.0.1:5099$endpoint"
}
assert_restored() {
    local i
    for i in {1..20}; do
        if systemctl is-active --quiet "$unit" &&
            probe "$bootstrap" /api/health 2>/dev/null | jq -e '.ok == true' >/dev/null &&
            probe "$managed" /api/servers >/dev/null 2>&1; then
            [[ ! -e "$active.previous" && ! -e "$active/.update-health-token" ]]
            cmp -s -- "$scratch/original-config" "$active/appsettings.json"
            cmp -s -- "$scratch/original-unit" "$unit_path"
            [[ "$(cat "$backups/backups/fixture.txt")" == 'existing backup fixture' ]]
            return 0
        fi
        sleep 1
    done
    echo "Restored service did not authenticate using both prior credentials." >&2
    return 1
}
run_install good
systemctl is-active --quiet "$unit"
[[ -d "$games" && -d "$backups/backups" ]]
runuser -u gsc -- test -w "$games"
runuser -u gsc -- test -w "$backups/backups"
probe "$bootstrap" /api/health | jq -e '.ok == true' >/dev/null
managed="$(/usr/bin/curl -fsS --max-time 5 -X POST -H "Authorization: Bearer $bootstrap" \
    -H 'Content-Type: application/json' -d '{"id":"installer-smoke","name":"Installer smoke","role":"Admin"}' \
    http://127.0.0.1:5099/api/tokens | jq -er '.token')"
[[ -n "$managed" ]]
cp -- "$active/appsettings.json" "$scratch/original-config"
cp -- "$unit_path" "$scratch/original-unit"
printf '%s' 'existing backup fixture' > "$backups/backups/fixture.txt"
run_install good
assert_restored
echo 'Complete release installer: clean install and successful upgrade passed.'

if run_install early; then
    echo 'Incomplete candidate was incorrectly accepted.' >&2; exit 1
fi
assert_restored
echo 'Complete release installer: early failure and automatic recovery passed.'

if run_install wrong; then
    echo 'Wrong-version candidate was incorrectly accepted.' >&2; exit 1
fi
assert_restored
shopt -s nullglob
failed_payloads=("$active".failed-*)
[[ "${#failed_payloads[@]}" -eq 2 ]]
echo 'Complete release installer: version mismatch and authenticated rollback passed.'

# A retry with an unresolved old payload must leave the running service
# and old state alone.
pid_before="$(systemctl show "$unit" --property=MainPID --value)"
mkdir "$active.previous"
printf '%s' 'retain me' > "$active.previous/fixture"
if run_install good; then
    echo 'Retry overwrote an unresolved previous payload.' >&2; exit 1
fi
[[ "$(cat "$active.previous/fixture")" == 'retain me' ]]
[[ "$(systemctl show "$unit" --property=MainPID --value)" == "$pid_before" ]]
rm -- "$active.previous/fixture"
rmdir -- "$active.previous"
assert_restored
echo 'Complete Linux installer rehearsal passed.'


# Reuse the actual installed service for the source-build transaction. The
# build itself is already covered by CI. Substitute dotnet publish output
# with the same tested candidate and deliberately inject failures.
cat > "$scratch/bin/dotnet" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
case "$1" in
    --list-sdks) echo '10.0.100 [/fixture/sdk]' ;;
    msbuild) echo "$GSC_FIXTURE_SOURCE_VERSION" ;;
    publish)
        shift
        out=""
        while (($#)); do
            if [[ "$1" == -o ]]; then out="$2"; shift 2; else shift; fi
        done
        [[ -n "$out" && -d "$out" ]]
        if [[ "$GSC_FIXTURE_SOURCE_MODE" == build-failure ]]; then exit 1; fi
        cp -a -- "$GSC_FIXTURE_SOURCE_PAYLOAD/." "$out/"
        ;;
    *) exit 1 ;;
esac
SH
chmod 700 "$scratch/bin/dotnet"
run_source_install() {
    local mode="$1" source_version="$version"
    [[ "$mode" != wrong ]] || source_version=9999.9999.9999
    env PATH="$scratch/bin:$PATH" INSTALL_DIR="$active" SERVICE_USER=gsc \
        GAME_ROOT="$games" BACKUP_ROOT="$backups/backups" \
        GSC_FIXTURE_SOURCE_VERSION="$source_version" GSC_FIXTURE_SOURCE_MODE="$mode" \
        GSC_FIXTURE_SOURCE_PAYLOAD="$scratch/payload" \
        bash "$repo_root/deploy/linux/install.sh"
}

pid_before="$(systemctl show "$unit" --property=MainPID --value)"
if run_source_install build-failure; then
    echo 'Failed source build was incorrectly accepted.' >&2; exit 1
fi
[[ "$(systemctl show "$unit" --property=MainPID --value)" == "$pid_before" ]]
assert_restored
echo 'Source installer: build failure leaves the original service running.'

# Reject a symlink during state copy before moving the original payload.
ln -s -- "$scratch/original-config" "$active/agent.pfx"
if run_source_install good; then
    echo 'Source installer accepted unsafe state.' >&2; exit 1
fi
[[ -L "$active/agent.pfx" ]]
rm -- "$active/agent.pfx"
assert_restored
echo 'Source installer: failed state copy retains and restarts the original service.'

run_source_install good
assert_restored
echo 'Source installer: successful upgrade preserves credentials and backups.'

if run_source_install wrong; then
    echo 'Wrong-version source candidate was incorrectly accepted.' >&2; exit 1
fi
assert_restored
failed_payloads=("$active".failed-*)
[[ "${#failed_payloads[@]}" -eq 3 ]]
echo 'Source installer: authenticated health failure restores original service and retains failed payload.'
