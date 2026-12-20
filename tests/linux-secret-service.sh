#!/usr/bin/env bash
# Start a private bus and throwaway keyring. Never use the desktop session.
set -euo pipefail
for tool in pwsh secret-tool dbus-run-session gnome-keyring-daemon; do
    command -v "$tool" >/dev/null || { echo "Missing $tool" >&2; exit 1; }
done
umask 077
scratch=$(mktemp -d /tmp/cb-keyring.XXXXXXXX)
trap 'rm -rf -- "$scratch"' EXIT
export HOME="$scratch" XDG_RUNTIME_DIR="$scratch/run" XDG_DATA_HOME="$scratch/data"
export XDG_CONFIG_HOME="$scratch/config" XDG_CACHE_HOME="$scratch/cache" CB_ISOLATED_KEYRING=yes
mkdir -p "$XDG_RUNTIME_DIR" "$XDG_DATA_HOME" "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME"
unset GNOME_KEYRING_CONTROL DBUS_SESSION_BUS_ADDRESS
cd "$(dirname "$0")/.."
dbus-run-session -- bash -eu -c '
    printf "%s" "synthetic-keyring-passphrase" | gnome-keyring-daemon --unlock --components=secrets >/dev/null
    gnome-keyring-daemon --start --components=secrets >/dev/null
    pwsh -NoLogo -NoProfile -File tests/e2e.ps1 -Protector secret-service "$@"
' -- "$@"
