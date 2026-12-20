#!/usr/bin/env sh
set -eu
cd "$(dirname "$0")/.."
echo "Start in separate terminals:"
echo "Supply one protected CB_ADMIN_TOKEN (32+ random characters) to BrokerHost, cbctl and Approval UI."
echo "  dotnet run --project src/CredentialBroker.BrokerHost"
echo "  dotnet run --project src/CredentialBroker.ApprovalUi"
echo "Then configure your MCP host with src/CredentialBroker.Mcp."
echo "Pair it first: dotnet run --project src/CredentialBroker.Cli -- client pair my-local-agent"
echo "Set CB_CLIENT_ID=my-local-agent and the returned one-time CB_CLIENT_TOKEN only in the MCP environment."
