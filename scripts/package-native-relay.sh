#!/usr/bin/env bash
# Stage the native executable and preserve the .NET apphost/runtime as a fallback.
set -euo pipefail
out=${1:?Supply published .NET package directory}
native=${2:?Supply statically linked Rust binary}
test -x "$out/GameServerControl.Relay"
test -x "$native"
mv "$out/GameServerControl.Relay" "$out/GameServerControl.Relay.Dotnet"
install -m755 "$native" "$out/GameServerControl.Relay.Native"
install -m755 deploy/relay/launch-relay.sh "$out/GameServerControl.Relay"
