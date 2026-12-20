# Security notes — v0.3 preview

Dedicated binding tokens authenticate isolated broker scopes. A launcher sharing one token between chats also shares authorization. See the [host matrix](docs/CONVERSATIONS.md#host-support). Keep registry editing disabled unless the local browser is trusted with command configuration. Script hashing covers the entry script only. Descendants can inherit environment variables. Provider-side permissions and revocation remain separate from broker policy.

## Classification

The repository is a personal-development architecture prototype. It demonstrates brokered secret usage and access-control flows. It is not yet a production security boundary.

## Trust assumptions

- The local OS account/session hosting the personal prototype is trusted.
- Local administrator/root/kernel compromise is out of scope.
- A malicious process running as the same trusted user is not assumed to be fully isolated from the broker.
- Public and admin endpoints are separated and the RPC principal is bound to server-derived OS peer identity (Windows SID, Linux UID, macOS UID/GID). Stateful public calls require a paired-client token and admin calls require a separate admin token; OS account separation and verified human presence remain deployment requirements for sensitive use.
- Production-like resources can demonstrate approval policy; typed production transports are not yet implemented.

## Implemented controls

- MCP has no plaintext secret-return operation.
- Stateful public RPC calls require a random paired-client token bound to the OS peer that completed pairing. The registry stores token hashes only.
- Admin RPC uses a separate `CB_ADMIN_TOKEN`; MCP does not receive it. The approval UI checks request origin and a per-process CSRF token.
- Generated secrets return references only.
- Resource environment and delivery modes come from broker configuration, not agent claims.
- Grants are bound to principal/session/resource and have absolute expiration.
- Authorization is checked again immediately before resolving credentials for process use.
- Vault entries use AES-GCM with authenticated metadata and random nonces.
- Vault master key is protected by a platform provider:
  - Windows DPAPI CurrentUser,
  - macOS Keychain,
  - Linux Secret Service,
  - explicit PBKDF2/AES-GCM passphrase fallback for headless hosts.
- Windows local RPC server uses `PipeOptions.CurrentUserOnly` in the prototype.
- Linux/macOS Unix socket and runtime directory are restricted to the current user by filesystem mode.
- Process secrets are supplied only in a newly created process environment, not command-line arguments or global environment.
- Process environment starts from a small cross-platform allowlist rather than copying the entire broker environment.
- Captured stdout/stderr is bounded and exact secret values used by that execution are redacted.
- Audit contains metadata/identifiers rather than secret values.
- Resource configuration validates platform process launch definitions and environment-variable names.

## Important limitations

OS peer binding plus pairing prevents unregistered and tokenless clients from claiming paired logical client IDs. It does not isolate mutually untrusted processes running as the same OS account; that account remains inside the local trust boundary.

The runner assigns a trusted shim to a Windows Job Object before the shim receives target launch data; Unix uses a dedicated process group. These controls manage descendants and cancellation, but do not provide a security sandbox or separate execution identity.

Exact-value redaction is a secondary guard only. A workload that receives a secret can transform, encode or transmit it.

The passphrase protector necessarily holds the passphrase in managed process memory. It should be used only when an OS credential store is unavailable and the value is injected from an external protected runtime mechanism.

Revoking a broker grant blocks future brokered use and can terminate managed local processes, but it cannot undo completed actions or invalidate a copied static credential unless the upstream provider supports revocation/rotation.

## Reporting

Treat accidental plaintext credentials committed to the repository, exposed via MCP, written to audit output, or placed in process command lines as security defects.
