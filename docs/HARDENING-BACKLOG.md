# Hardening backlog after v0.2

Priority order for moving from a personal-development prototype to a defensible production profile.

1. **Complete client identity beyond OS-user binding**
   - v0.2 already binds server-derived Windows/Unix peer identity to the logical client ID.
   - Normalize Windows identity to a stable SID rather than display-name-only identity (implemented).
   - Persist registered client instances/keys and require pairing (implemented with a local paired token + peer binding).
   - Prevent an unpaired process from claiming a registered client ID (implemented); same-user process isolation remains an OS trust limitation.
   - Add replay-resistant instance/channel binding where needed.

2. **Separate approval/admin trust boundary**
   - Separately authenticated admin endpoint (implemented with `CB_ADMIN_TOKEN`); a distinct OS identity remains recommended for sensitive deployments.
   - User-presence verification for production grants.
   - Bind approval to immutable request hash + policy version.
   - Protect approval UI against cross-site requests (same-origin + per-process CSRF token implemented); verified user presence against agent-controlled browser automation remains open.

3. **Harden process execution per platform**
   - Windows: assign trusted launcher to a kill-on-close Job Object before it receives target launch data (implemented); separate identity remains open.
   - Linux: process group/session and kill-on-revoke (implemented); `prctl`/cgroup/systemd scope and separate UID/container remain open.
   - macOS: process group and kill-on-revoke (implemented); sandbox/identity controls remain open.
   - Canonical executable/file identity and plugin/config loading policy.

4. **Workspace/project identity**
   - Registered workspace roots.
   - Canonical path/file identity checks.
   - Do not treat caller-provided project strings as proof of workspace identity.
   - Atomically consumed one-shot grants (implemented for ProcessEnv process execution; extend to future connector operations).

5. **Persistent broker metadata**
   - Versioned, bounded atomic JSON snapshot for unexpired sessions, requests and hashed idempotency index (implemented; SQLite migrations remain open).
   - Pending approvals survive restart; expired requests are reconciled on restore (implemented).
   - Active grants and executions are never restored; previously approved requests become cancelled (implemented fail-closed behavior).
   - Runtime client pairing is persisted separately; resource configuration remains immutable JSON loaded at startup.
   - Full lease reconciliation and durable audit correlation remain open; the process shim contains/cleans child processes on supported platforms.
   - Snapshot excludes request/decision free text and raw idempotency keys; vault secret values remain in the separately encrypted vault.

6. **Typed service connectors**
   - Start with read-only Artifactory/GHES/TeamCity operations.
   - Fixed registered origin + TLS identity validation.
   - Per-operation input schema and output filtering.
   - No arbitrary URL/HTTP proxy under a production token.
   - Provider-specific TTL/revocation capability reporting.

7. **SSH broker**
   - Broker-managed connections first.
   - Host key/CA pinning.
   - Separate capabilities for command, interactive shell, SFTP and forwarding.
   - Short-lived SSH certs where available.
   - Destination-constrained agent only after client/platform compatibility tests.

8. **Paired remote runner**
   - Pairing ceremony and stable runner identity.
   - Mutual authenticated encrypted transport.
   - Short-lived execution capability bound to grant/resource/runner.
   - Credential resolution at the runner where possible.
   - Heartbeat, revoke, lease expiry, orphan cleanup and reconnect rules.
   - No generic privileged remote shell endpoint.

9. **Audit and incident handling**
   - Stable versioned event schema.
   - Remote append-only sink.
   - Provider/server correlation IDs.
   - Mandatory-audit fail-closed policy for sensitive operations.
   - Secret-scanning tests for logs and diagnostics.

10. **Secret lifecycle / external providers**
    - External vault adapters.
    - Dynamic credential issuers.
    - Provisioner cleanup queue for temporary accounts/passwords.
    - Rotation and confirmed revocation states.
    - Explicit encrypted export/import for host migration.

11. **Packaging and service integration**
    - Windows service/user service packaging.
    - systemd user/service unit.
    - macOS LaunchAgent/LaunchDaemon packaging.
    - Signed binaries/packages and update strategy.
