#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
version=$(cat "$root/current")
case "$version" in *[!a-zA-Z0-9.-]*|'') exit 1;; esac
exec "$root/versions/$version/BrokerHost/CredentialBroker.BrokerHost"
