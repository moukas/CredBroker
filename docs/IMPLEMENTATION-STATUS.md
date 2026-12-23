# Implementation status — v0.3.0-rc.2

See [conversation binding and the host matrix](CONVERSATIONS.md), [PowerShell](POWERSHELL.md) and [installation](INSTALL.md).

| Area | Status | Notes |
|---|---|---|
| [Vault backup and recovery](BACKUPS.md) | Implemented | OS authorization, age archives, verified recipients, in-memory schedule, selective disabled restore and staged profile review |
| Resource registry | Implemented | Validated JSON, opt-in admin updates, revision check, backup, affected access invalidation |
| Resource JSON schema | Implemented | `config/resources.schema.json` |
| Project/workspace registry | Not implemented | Project name is context, not trusted workspace identity |
| Sessions | Implemented | OS peer + paired client + optional dedicated conversation token |
| Access requests | Implemented | Immutable content hash and state transitions |
| Idempotency key | Implemented | Principal + content hash |
| Dev/local auto-policy | Implemented | TTL caps |
| Per-profile approval | Implemented | [Auto, Manual, Identity and ProdAdmin](APPROVALS.md) |
| Admin RPC authentication | Implemented | Separate `CB_ADMIN_TOKEN`, at least 32 characters; token is checked in constant time |
| Grants | Implemented | Absolute expiry + revoke; ProcessEnv process grants are atomically consumed by one execution attempt |
| Process leases | Implemented | Revoked/expired grant cancels managed execution |
| Temporary secret generation | Implemented | Secure random, opaque reference, TTL |
| Static secret import | Implemented | Single-value CLI and dashboard import, typed UI import for [11 credential kinds](CREDENTIALS.md) |
| Encrypted local vault | Implemented | AES-GCM + platform key protector |
| Windows key protection | Implemented | DPAPI CurrentUser |
| Linux key protection | Implemented | Secret Service via `secret-tool`; explicit passphrase fallback |
| macOS key protection | Implemented | Keychain via Security.framework |
| v0.1 Windows vault migration | Implemented | Legacy `masterkey.dpapi` can be rewrapped on Windows |
| Vault file permissions | Implemented | Unix vault dir 0700, sensitive files 0600 |
| Single broker instance per home | Implemented | Held lock file |
| Cross-platform local RPC | Implemented | Named Pipe / Unix domain socket |
| OS peer identity binding | Implemented | Windows SID/PID, Linux `SO_PEERCRED` UID/PID, macOS `getpeereid` UID/GID |
| Same-user client registration/pairing | Implemented as paired bearer token + OS peer binding | Pair/revoke through local admin CLI; same-user process isolation still depends on OS account trust |
| Process env injection | Implemented | New process only, minimal inherited env |
| Process launcher shim | Implemented | Receives launch data only after platform containment is established |
| Multiplatform process profiles | Implemented | `windows`/`linux`/`macos`/`default` launch variants |
| Output bounding/redaction | Implemented | 256 KiB per stream + exact-value redaction |
| Audit | Implemented | JSONL metadata |
| MCP stdio adapter | Implemented | Minimal JSON-RPC subset; self-describing tools and filtered discovery, no secret getter or approval tool |
| Approval UI | Implemented | Czech live queue, approval, revoke, clients, vault import, audit, opt-in profile forms and JSON editor |
| Cross-platform CI definition | Implemented | Windows/Ubuntu/macOS GitHub Actions matrix |
| Process containment | Partially implemented | Windows kill-on-close Job Object assigned before target launch data; Linux/macOS process groups; cgroups, macOS sandbox and separate identity remain TODO |
| Persistent sessions and requests | Implemented as a bounded JSON snapshot | Unexpired ordinary sessions and version-matched pending requests survive restart; approved requests become Cancelled and grants/executions are never restored; reasons and raw idempotency keys are omitted |
| Persistent-state recovery | Implemented | Atomic replace, size/schema checks, Unix owner-only permissions; SQLite migrations, durable leases and richer orphan reconciliation remain TODO |
| Typed API connectors | Interface/roadmap | No generic production proxy fallback |
| SSH broker | Interface/roadmap | No generic shell implementation |
| External vault/issuer | Interface/roadmap | Extension points exist |
| Paired remote runner | Contract/roadmap | Execution boundary exists; network protocol intentionally not implemented |
