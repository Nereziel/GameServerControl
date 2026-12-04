#!/usr/bin/env bash
set -euo pipefail

# Exercise the actual checksum verification function extracted from each
# release installer, not a copy of its implementation.
root="$(cd "$(dirname "$0")/.." && pwd)"
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT

for case in "deploy/linux/install-from-release.sh:GameServerControl-Agent-linux.tar.gz" \
            "deploy/relay/install-from-release.sh:GameServerControl-Relay-linux.tar.gz"; do
    installer="${case%%:*}"
    asset="${case#*:}"
    awk '/^verify_release_checksum\(\) \{$/ { active = 1 } active { print; if ($0 == "}") exit }' \
        "$root/$installer" > "$scratch/function.sh"
    if ! grep -q '^verify_release_checksum() {' "$scratch/function.sh"; then
        echo "Missing release-integrity verifier in $installer" >&2
        exit 1
    fi
    # shellcheck disable=SC1091
    source "$scratch/function.sh"
    printf 'Known release payload fixture\n' > "$scratch/archive.tar.gz"
    digest="$(sha256sum "$scratch/archive.tar.gz" | awk '{print $1}')"
    printf '%s  %s\n' "$digest" "$asset" > "$scratch/SHA256SUMS"
    verify_release_checksum "$scratch/SHA256SUMS" "$asset" "$scratch/archive.tar.gz" ||
        { echo "Valid release archive rejected: $installer" >&2; exit 1; }

    printf 'tampered' >> "$scratch/archive.tar.gz"
    if verify_release_checksum "$scratch/SHA256SUMS" "$asset" "$scratch/archive.tar.gz"; then
        echo "Tampered release accepted: $installer" >&2
        exit 1
    fi

    printf 'Known release payload fixture\n' > "$scratch/archive.tar.gz"
    printf '%s  %s\n' "$digest" "$asset" >> "$scratch/SHA256SUMS"
    if verify_release_checksum "$scratch/SHA256SUMS" "$asset" "$scratch/archive.tar.gz"; then
        echo "Duplicate checksum entry accepted: $installer" >&2
        exit 1
    fi

    printf '%s  another-file\n' "$digest" > "$scratch/SHA256SUMS"
    if verify_release_checksum "$scratch/SHA256SUMS" "$asset" "$scratch/archive.tar.gz"; then
        echo "Missing checksum entry accepted: $installer" >&2
        exit 1
    fi
    echo "$installer: checksums validated against valid, tampered, duplicate and missing inputs"
done

# Test the actual state-copy function embedded in both standalone Agent installers.
umask 077
for installer in deploy/linux/install-from-release.sh deploy/linux/install.sh; do
    awk '/^preserve_agent_state\(\) \{$/ { active = 1 } active { print; if ($0 == "}") exit }' \
        "$root/$installer" > "$scratch/state-function.sh"
    grep -q '^preserve_agent_state() {' "$scratch/state-function.sh"
    source "$scratch/state-function.sh"
    src="$scratch/state-source"
    dest="$scratch/state-dest"
    rm -rf "$src" "$dest"
    mkdir -p "$src" "$dest"
    state=(appsettings.json appsettings.json.bak servers.json servers.json.bak tokens.json public-relay.json
        managed-hosts.json remembered-browsers.json secret-protection.key agent.pfx install-jobs.json
        diagnostics/server.json pending-deletions/receipt.json Logs/audit/audit-2026-12-03.jsonl)
    for name in "${state[@]}" obsolete.dll .update-health-token diagnostics/partial.tmp; do
        mkdir -p "$(dirname "$src/$name")"
        printf '%s' "fixture:$name" > "$src/$name"
    done
    preserve_agent_state "$src" "$dest"
    for name in "${state[@]}"; do
        cmp "$src/$name" "$dest/$name"
        [[ "$(stat -c '%a' "$dest/$name")" == 600 ]]
    done
    for name in obsolete.dll .update-health-token diagnostics/partial.tmp; do
        [[ ! -e "$dest/$name" ]]
    done
    rm "$src/agent.pfx"
    ln -s "$scratch/archive.tar.gz" "$src/agent.pfx"
    if preserve_agent_state "$src" "$dest"; then
        echo "State preservation followed a symlink: $installer" >&2; exit 1
    fi
    echo "$installer: upgrade state preserved, stale payload excluded and symlink rejected"
done

# Exercise the exact production rollback directory transaction without touching
# systemd, production paths or actual credentials.
awk '/^restore_previous_agent_payload\(\) \{$/ { active=1 } active { print; if ($0 == "}") exit }' \
    "$root/deploy/linux/install-from-release.sh" > "$scratch/rollback-function.sh"
source "$scratch/rollback-function.sh"
active="$scratch/active"
previous="$scratch/previous"
failed="$scratch/failed"
mkdir -p "$active" "$previous"
printf old > "$previous/appsettings.json"
printf incomplete > "$active/appsettings.json"
mkdir "$failed"
if restore_previous_agent_payload "$active" "$previous" "$failed"; then
    echo 'Rollback overwrote an occupied failed-payload path.' >&2; exit 1
fi
[[ "$(cat "$previous/appsettings.json")" == old ]]
[[ "$(cat "$active/appsettings.json")" == incomplete ]]
rmdir "$failed"
restore_previous_agent_payload "$active" "$previous" "$failed"
[[ "$(cat "$active/appsettings.json")" == old ]]
[[ "$(cat "$failed/appsettings.json")" == incomplete ]]
[[ ! -e "$previous" ]]
if restore_previous_agent_payload "$active" "$previous" "$scratch/another-failed"; then
    echo 'Rollback accepted a missing previous payload.' >&2; exit 1
fi
[[ "$(cat "$active/appsettings.json")" == old ]]
echo 'Production Linux rollback directory transaction passed.'
