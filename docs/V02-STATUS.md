# v0.2 implementation status

## Implemented in this prototype

- Cross-platform local RPC transport selection.
- Windows Named Pipes.
- Linux/macOS Unix domain sockets with mode 0600.
- Platform-neutral broker/MCP/CLI/UI contract.
- OS-specific vault key protection abstraction.
- Windows DPAPI CurrentUser implementation.
- macOS Keychain-backed wrapping-key implementation using Security.framework P/Invoke.
- Linux Secret Service-backed wrapping-key implementation using `secret-tool` when available.
- Explicit PBKDF2/AES-GCM passphrase fallback for headless hosts.
- Platform-specific process launch definitions in resource configuration.
- Cross-platform minimal environment inheritance.
- Remote execution backend contract for a future paired runner.
- Windows PowerShell and Unix `/bin/sh` demo launch profiles.
- Shell build/demo scripts in addition to PowerShell scripts.

## Still prototype / intentionally incomplete

- Replay-resistant channel binding beyond the paired token + OS peer binding.
- Separate Windows workload identity and same-user process isolation.
- cgroups on Linux and sandbox isolation on macOS.
- Actual paired remote-runner protocol, pairing and mutual authentication.
- Typed GHES, TeamCity and Artifactory connectors.
- Broker-managed SSH transport.
- SQLite migrations, durable leases and full orphan reconciliation (sessions and pending requests persist; active grants fail closed on restart).
- Strong user-presence verification for production approval.
- Typed connectors, production SSH and remote runner remain unimplemented.
