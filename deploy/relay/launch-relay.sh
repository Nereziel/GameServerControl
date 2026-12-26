#!/bin/sh
# Keep the existing service and API path. exec leaves no resident wrapper.
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
implementation=${Relay__Implementation:-auto}
case "$implementation" in
  dotnet) exec "$root/GameServerControl.Relay.Dotnet" "$@";;
  native)
    exec "$root/GameServerControl.Relay.Native" "$@";;
  auto)
    # Installer-defined Tailnet HTTP is the supported native default.
    # Preserve the full .NET host for custom hosting configuration, TLS,
    # command-line options and standalone/manual deployments.
    case "${Relay__Bind:-}" in
      http://*)
        if [ "$#" -eq 0 ] && [ ! -f "$root/appsettings.json" ] &&
           [ ! -f "$root/appsettings.${DOTNET_ENVIRONMENT:-${ASPNETCORE_ENVIRONMENT:-Production}}.json" ] &&
           ! env | grep -Eiq '^(Kestrel__|ASPNETCORE_|DOTNET_URLS=|URLS=)'; then
          exec "$root/GameServerControl.Relay.Native"
        fi
        ;;
    esac
    exec "$root/GameServerControl.Relay.Dotnet" "$@";;
  *) echo "Invalid Relay__Implementation (auto, native or dotnet)." >&2; exit 1;;
esac
