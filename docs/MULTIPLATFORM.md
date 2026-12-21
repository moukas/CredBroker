# Multiplatform foundation (v0.2)

The broker targets Windows, Linux and macOS from the same Core/MCP contracts.

## Platform boundaries

| Capability | Windows | Linux | macOS |
|---|---|---|---|
| Local IPC | Named Pipe | Unix domain socket | Unix domain socket |
| Local IPC restriction | `CurrentUserOnly` Named Pipe + peer user identity | socket mode 0600 + `SO_PEERCRED` | socket mode 0600 + `getpeereid` |
| Vault master-key protection | DPAPI CurrentUser | Secret Service (`secret-tool`) | Keychain (Security.framework) |
| Headless fallback | `CB_VAULT_PASSPHRASE` | `CB_VAULT_PASSPHRASE` | `CB_VAULT_PASSPHRASE` |
| Process execution | .NET Process (prototype) | .NET Process (prototype) | .NET Process (prototype) |
| Managed process containment | Windows Job Object via pre-assigned launch shim | process group; cgroup/systemd scope TODO | process group; sandbox/identity TODO |
| Desktop UI | WebView2 | WebKitGTK 4.1 and Python GI | WKWebView with Swift (untested) |
| MCP | stdio | stdio | stdio |

`CB_VAULT_PASSPHRASE` is intended for headless/CI-style deployment where it is injected from an external protected runtime secret. It must not be committed to config or source control.

## Resource process profiles

Process resources no longer contain one Windows executable. They contain `platforms.windows`, `platforms.linux` and `platforms.macos` launch definitions. Authorization remains attached to the same resource ID; only the OS-specific launch mechanics differ.

## IPC identity caveat

The broker binds logical client IDs to server-derived OS peer identity. Windows derives a stable SID from the Named Pipe client, Linux uses `SO_PEERCRED`, and macOS uses `getpeereid`. Stateful public calls also require a random paired-client token; only its hash is persisted in an owner-only registry. Same-user processes remain within one trust boundary, and the admin endpoint still relies on the local OS account.

## Remote runner direction

`IExecutionBackend` and execution-target records establish the boundary for a paired remote runner. The intended model is:

LLM/MCP -> local broker -> authenticated paired runner -> workload

A credential should be resolved at the narrowest trusted boundary possible; production credentials should not be sent to the machine hosting the LLM when execution can occur on a dedicated runner.
