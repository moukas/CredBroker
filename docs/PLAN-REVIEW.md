# Review of the v0.3–v0.5 plan

**Recommendation.** Proceed with the [v0.3 vertical slice](ROADMAP.md#release-sequence). Demonstrate that two conversations using one paired MCP client cannot share approvals before building the full administration UI. Keep the existing one-shot workflow available throughout migration.

Scope covers the local v0.2 source and design. This review does not certify production isolation or establish which MCP hosts supply trusted conversation context.

## Release blockers

| Priority | Finding and evidence | Required decision and acceptance test |
|---|---|---|
| P0 before reusable consent | [OpenSessionInput](../src/CredentialBroker.Contracts/DTOs.cs) accepts a project and TTL. A conversation label supplied in tool arguments provides no independent evidence of origin. | For each supported host, document who supplies the ID, how it is authenticated on every call and how close/reconnect works. Attempt cross-conversation status, execution and release using the same paired client. Deny all three. If the host cannot distinguish conversations, disable reusable consent and explain the limitation in MCP and UI. |
| P0 before profile editing | [ApproveAsync](../src/CredentialBroker.Core/BrokerRuntime.cs) looks up the current resource by ID and clamps TTL. Pending requests can survive registry changes across restart. | Bind requests to immutable configuration and policy versions. Cancel stale or missing profiles, including legacy unversioned pending requests after migration. Test deletion, credential rotation and a Sandbox → Prod change under the same ID. Invalidate affected consent and stop managed executions. |
| P0 before richer discovery | [RpcDispatcher](../src/CredentialBroker.BrokerHost/RpcDispatcher.cs) exempts `resources.list` from pairing. [ListResources](../src/CredentialBroker.Core/BrokerRuntime.cs) returns the whole registry. | Require pairing for both old and new inventory methods and enforce visibility on direct lookups and requests. Keep anonymous help generic. Document the compatibility change and test that unpaired and unauthorized clients receive no private inventory. |
| P0 before direct PowerShell delivery | A workload receiving a token or credential object can copy it. A process can pass environment variables to descendants. See the [threat model](THREAT-MODEL.md). | Require a registered, trusted workload and approved delivery mode. Reject arbitrary inline commands and modified scripts for direct delivery. If strict single-process secrecy is required, disable ENV for that profile and use a broker-mediated connector. |
| P0 before sensitive production use | The local approval UI uses an admin token and browser checks. A browser controlled by the agent cannot independently attest to a human decision. | Require an independent approval path with verified user presence for sensitive deployments. Until the full production gate passes, use simulated production profiles for acceptance tests. |

## Additional design decisions

- **Lifetime and concurrency.** A time limit is a ceiling on consent. It must never extend access to another conversation. Preserve the [current policy caps](../src/CredentialBroker.Core/DefaultPolicyEngine.cs). Race two executions against revoke and expiry. Each accepted run must have a unique grant. Retrying the same execution request must not start a duplicate process.
- **Meaning of permissions.** A read-only profile needs an appropriately scoped provider credential. Display declared and provider-verified scopes separately. Revoking local access cannot invalidate copies of static tokens. Keep provider rotation and revocation as explicit operations.
- **MCP ergonomics.** Extend `session_open` and `session_close` instead of maintaining a second conversation API. Include examples for missing pairing, denied access, waiting for approval, unsupported delivery and expired consent. Validate examples against tool schemas and run them against a clean demo installation.
- **Audit.** Correlate client, conversation, consent, request, profile version, grant and execution IDs. Exclude secrets, command output and free-form conversation content. Verify audit continuity across restart.
- **Scope control.** The first UI increment only needs discovery, approval, active access and revoke. Add editing after version checks pass. Keep typed connectors, SSH and remote runners on the existing M2–M5 track. Bring a typed connector forward if the first real workload cannot safely receive credentials.

## First implementation checkpoint

Record a host capability matrix for the actual Windows MCP client first, then macOS and Linux. Include evidence for context origin, concurrent conversations, reconnect, close and fallback. Run the synthetic two-conversation scenario from the roadmap. A host without trusted binding passes only the restricted one-shot workflow. Report reusable approval as unavailable for that host.
