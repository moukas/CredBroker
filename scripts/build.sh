#!/usr/bin/env sh
set -eu
configuration=Release
test_suite=no
e2e=no
for arg in "$@"; do
    case "$arg" in
        --debug) configuration=Debug ;;
        --test) test_suite=yes ;;
        --e2e) test_suite=yes; e2e=yes ;;
        *) echo "Usage: $0 [--debug] [--test] [--e2e]" >&2; exit 2 ;;
    esac
done
cd "$(dirname "$0")/.."
dotnet restore CredentialBroker.sln
dotnet build CredentialBroker.sln -c "$configuration" --no-restore
if [ "$test_suite" = yes ]; then
    dotnet run --project tests/CredentialBroker.SmokeTests -c "$configuration" --no-build
fi
if [ "$e2e" = yes ]; then
    pwsh -NoLogo -NoProfile -File ./tests/e2e.ps1 -Configuration "$configuration"
fi
