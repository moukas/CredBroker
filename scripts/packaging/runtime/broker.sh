#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
version=$(cat "$root/current")
case "$version" in *[!a-zA-Z0-9.-]*|'') exit 1;; esac
: "${CB_RESOURCE_CONFIG:=$root/config/resources.json}"
export CB_RESOURCE_CONFIG
exec "$root/versions/$version/BrokerHost/CredentialBroker.BrokerHost"
