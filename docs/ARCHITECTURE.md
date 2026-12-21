# Prototype architecture — v0.2

```mermaid
flowchart LR
  LLM[LLM / MCP host] -->|stdio JSON-RPC| MCP[MCP adapter]
  MCP -->|local public RPC| BROKER[Broker Host / Core]
  UI[Approval UI] -->|local admin RPC| BROKER
  CLI[cbctl] -->|local admin RPC| BROKER

  BROKER --> REG[Resource registry]
  BROKER --> VAULT[Encrypted file vault]
  BROKER --> AUDIT[JSONL audit]
  BROKER --> RUNNER[Local execution backend]
  RUNNER --> PROC[Registered process]

  BROKER -. future authenticated channel .-> RR[Paired remote runner]
  BROKER -. future typed operation .-> API[GHES / TeamCity / Artifactory]
  BROKER -. future brokered session .-> SSH[SSH target]
```

## Stable architectural boundaries

### MCP adapter

The adapter translates MCP tool calls to local broker RPC. It references Contracts + Transport only. It cannot instantiate the vault or key protector and exposes no plaintext-secret retrieval method.

### Broker Core

`BrokerRuntime` remains the authority for session ownership, resources, policy evaluation, immutable requests, approvals, grant expiry, per-use authorization, process lease tracking, temporary-secret namespace rules and audit events.

Resource policy is platform-neutral. A process resource may contain OS-specific launch definitions, but the agent still requests the same resource/capability and cannot choose a weaker platform policy.

### Public vs admin plane

Two separate local endpoints are used. On Windows they are distinct Named Pipes; on Linux/macOS they are distinct Unix domain sockets. The admin endpoint requires a separate `CB_ADMIN_TOKEN`; the MCP process receives only its paired client token. RPC runs over TLS with application-specific certificate pins. Desktop UI dispatches the same form handlers in memory. Native dialogs collect credential values outside the HTML renderer. See [desktop security](LOCAL-UI-SECURITY.md).

The broker derives an OS peer identity server-side and binds it to the declared client ID: Windows uses the Named Pipe client's stable SID (and records client PID when available), Linux uses `SO_PEERCRED`, and macOS uses `getpeereid`. Stateful public RPC calls also require a paired client token stored as a hash and bound to that peer identity. Pairing reduces accidental or unregistered client claims; processes running as the same OS account remain inside the local trust boundary.

### Secret store

Each secret is independently AES-GCM encrypted with authenticated metadata. A random 256-bit vault master key is wrapped by `IKeyProtector`.

Current protectors:

- Windows DPAPI CurrentUser,
- macOS Keychain,
- Linux Secret Service,
- explicit passphrase fallback for headless deployments.

The ciphertext file therefore remains portable in format while OS-specific root-of-trust code stays outside Core.

### Local transport

`CredentialBroker.Transport` selects:

- Windows: Named Pipes,
- Linux/macOS: Unix domain sockets.

The wire format is still one JSON object per line because local RPC is intentionally small and inspectable. A remote runner must not reuse this transport unauthenticated over TCP.

### Process profiles

`ProcessProfileDefinition` contains a dictionary of `ProcessLaunchDefinition` keyed by `windows`, `linux`, `macos` or `default`.

Only the launch mechanics vary by OS. Allowed operations, delivery mode, approval policy, resource identity and secret bindings remain shared policy.

### Process runner

The runner starts a trusted `CredentialBroker.ProcessShim` with a minimal environment and bounded output capture. On Windows it assigns the shim to a kill-on-close Job Object before sending the target executable, arguments or secrets. On Linux/macOS the shim creates a dedicated process group before accepting launch data, enabling group termination. This is lifecycle containment, not a sandbox.

Future hardened backends are platform-specific behind an execution boundary:

- Windows: the pre-assigned Job Object is implemented; separate identity remains future work,
- Linux: process groups are implemented; optional cgroup/systemd scope and separate identity/container remain future work,
- macOS: process groups are implemented; sandbox/profile/identity remain future work.

### Remote runner

v0.2 introduces execution-target/backend contracts but no network implementation. A real paired runner requires explicit pairing, mutual authentication, channel encryption, runner identity/capabilities, replay protection, lease expiry/revocation and fail-closed reconnect behavior.
