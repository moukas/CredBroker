#!/usr/bin/env sh
set -eu
cd "$(dirname "$0")/.."
dotnet restore CredentialBroker.sln
dotnet build CredentialBroker.sln -c Release --no-restore
