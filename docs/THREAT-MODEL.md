# Threat model summary

The canonical design is `Credential-Broker-navrh-v0.1.md`. This file maps the main threats to the prototype.

| Threat | Prototype control | Remaining gap |
|---|---|---|
| LLM asks for plaintext token | No MCP `get_secret`; generated secrets return references | A permitted workload can still intentionally exfiltrate a secret it receives |
| Agent labels prod endpoint as dev | Environment belongs to registered resource | Registry administration is not yet strongly authenticated/versioned |
| Stolen grant ID used by another client | Runtime checks grant/session principal; paired token and OS peer identity are required | A malicious process under the same OS account can access the admin endpoint and remains inside the trust boundary |
| Secret appears on command line | Broker uses environment block, not CLI secret argument | Target process can inspect its own environment |
| Secret printed by tool | Exact-value redaction | Encoded/transformed leaks are not reliably detectable |
| Grant expires while process runs | Sweeper cancels execution; Windows Job Object and Unix process group stop managed descendants | cgroups, macOS sandbox and separate workload identity remain open |
| Broker restart resurrects prod access | Atomic state snapshot preserves sessions/pending requests but cancels approved requests and never restores grants/executions | Durable lease/audit reconciliation and SQLite migrations remain open |
| Prompt injection chooses arbitrary host | Resource is registry-selected | Typed API/SSH connectors are not implemented yet |
| Agent approves its own prod request through MCP | Approval methods absent from MCP; admin pipe requires separate `CB_ADMIN_TOKEN`; UI checks same-origin + CSRF token | Same-user admin-token distribution and verified human presence remain deployment responsibilities |
| Vault file copied | AES-GCM records + DPAPI-protected master key | Same-user compromise/admin/kernel remains in threat model |
| Audit leaks secrets | Metadata-only audit; no arguments/output | Provider/server audit correlation is future work |
| Expired broker secret assumed revoked remotely | Metadata distinguishes local expiry | Provisioner cleanup/revocation is future work |

## Production profile gate

Do not call the prototype “production isolated” until at least these are complete:

- trusted transport identity and pipe ACLs,
- approval channel outside agent control,
- hardened runner / workload isolation,
- typed connector with actual least-privilege downstream credential,
- provider-side revocation semantics,
- fail-closed sensitive audit,
- security review and adversarial tests.
