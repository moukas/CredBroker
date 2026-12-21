# Project structure — v0.2

```text
CredentialBroker.sln
Directory.Build.props
global.json

config/
  resources.json

src/
  CredentialBroker.Contracts/
    DTOs.cs
    Domain.cs
    Rpc.cs

  CredentialBroker.Core/
    Abstractions.cs
    BrokerRuntime.cs
    DefaultPolicyEngine.cs
    ExtensionPoints.cs
    ExecutionTargets.cs
    ProcessProfileResolver.cs
    SecretRedactor.cs

  CredentialBroker.ProcessShim/
    Program.cs

  CredentialBroker.Infrastructure/
    BasicProcessRunner.cs
    JsonBrokerStateStore.cs
    ClientPairingStore.cs
    EncryptedFileSecretStore.cs
    JsonlAuditSink.cs
    JsonResourceConfigLoader.cs
    KeyProtectors.cs

  CredentialBroker.Transport/
    BrokerPaths.cs
    LocalRpc.cs
    TransportEndpoints.cs

  CredentialBroker.BrokerHost/
    BrokerHostInfo.cs
    Program.cs
    RpcDispatcher.cs

  CredentialBroker.Mcp/
    McpToolCatalog.cs
    Program.cs

  CredentialBroker.Cli/
    Program.cs

  CredentialBroker.ApprovalUi/
    Program.cs

tests/
  CredentialBroker.SmokeTests/

scripts/
  build.ps1
  build.cmd
  start.cmd
  build.sh
  release.ps1
  packaging/
  codex-demo.py
  run-demo.cmd
  Demo/
  run-demo.sh

.github/workflows/
  ci.yml

docs/
  ARCHITECTURE.md
  MULTIPLATFORM.md
  V02-STATUS.md
  THREAT-MODEL.md
  HARDENING-BACKLOG.md
  ROADMAP.md
  MCP-CONTRACT.md
  Credential-Broker-navrh-v0.1.md
```

## Dependency direction

```text
Contracts
   ↑
Core
   ↑
Infrastructure

Contracts ← Transport

BrokerHost → Core + Infrastructure + Transport
ProcessShim → Contracts + Core
MCP        → Contracts + Infrastructure(paths only) + Transport
CLI        → Contracts + Infrastructure(paths only) + Transport
ApprovalUi → Contracts + Infrastructure(paths only) + Transport
SmokeTests → Contracts + Core + Infrastructure + BrokerHost
```

The MCP adapter still does not receive `ISecretStore`; access to the vault remains inside Broker Host composition.
