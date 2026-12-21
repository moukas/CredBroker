# Roadmap after v0.2

Windows is the primary development and release platform. Keep macOS and Linux in CI from the first change. Release numbers below are proposed targets. M0–M5 describe workstreams. See the [plan review](PLAN-REVIEW.md) for risks and release decisions and [implementation status](IMPLEMENTATION-STATUS.md) for shipped behavior.

## 0.3.0-rc.2 checkpoint

The release candidate for Windows and Linux x64 implements the dedicated-token path, filtered MCP discovery, versioned registry editing, approval dashboard, process delivery, PowerShell module and per-user packaging. See [validation](../VALIDATION.md) for tested scope. The remaining M1 work includes independent human approval, native host conversation attestation, workspace identity and stronger platform containment. Ubuntu x64 passed under WSL2. Native macOS, Linux desktop login and sign-in startup validation remain open. M2–M5 remain future work.

## Release sequence

### v0.3 — conversation approvals and credential management (M1)

Deliver in dependency order. Start with one paired client, two concurrent conversations and a single server with Sandbox read, Production read and Production write profiles. Use synthetic credentials throughout the demo.

1. **Registry and policy.** Give servers stable IDs and registered endpoints. Each environment under a server can have multiple named profiles. Store credential kind, private vault reference and version, permitted operations, delivery modes, approved executable or script, variable mapping, approval policy and maximum lifetime per profile. Allow the same endpoint across environments. Add explicit Sandbox alongside LocalTest, Dev, Staging and Prod. Default new profiles to manual approval. Allow explicit automatic approval for staging and sandbox. Require manual or OS-verified approval for production and OS verification on every ProdAdmin use. Map existing JSON resources to stable profile IDs without broadening access. Validate the migration before switching and retain a rollback copy.
2. **Conversation binding.** Extend `session_open` with host conversation context. Bind the session to the paired client, OS identity and verified conversation. Register workspace roots before using project identity for policy. Keep caller-supplied names and reasons as display metadata. When trusted context is unavailable, offer a clearly marked one-shot session only. Test two conversations multiplexed by the same client before enabling reuse.
3. **Consent and execution.** Offer single use or repeated use within one conversation until a deadline. Record the approved profile version, policy version, operation, delivery and workload identity. Cap expiry at the earliest applicable session, credential, policy or user deadline. For each run, revalidate consent and atomically issue and consume a fresh execution grant. Preserve the existing one-shot path. Close, expiry, revocation or client removal must block new runs and stop managed work. Restart clears reusable consent. Revalidate restored pending requests before approval.
4. **Self-describing MCP.** Extend the existing [MCP tools](MCP-CONTRACT.md) compatibly. Provide initialization instructions, `broker_help`, `servers_list`, `profiles_list`, `profile_describe` and `access_list`. Filter discovery by caller. Describe supported platforms, permissions, delivery, required inputs, examples, errors, pending status, expiry, release and session closure. Generate help and schemas from the same catalog. Keep vault references, secret values and administration outside discovery. Allow temporary opaque references as today.
5. **Web administration.** Extend ApprovalUi with a dashboard, requests, conversations, active permissions and processes. Show verified identity, unverified labels, environment, endpoint, profile, actual operations, delivery and expiry. Allow deny, approve once, approve for this conversation, shorten lifetime and revoke. Add server, profile, credential import/rotation, policy, paired client, settings and audit views through authenticated admin RPC. Never redisplay stored values. Show the effect of changes on existing access before applying them.

**Exit test.** From MCP instructions alone, discover the demo profiles, request access, approve in the UI and run twice with distinct grants. Verify the second conversation needs separate consent, changing environment or operation requires a new decision, and revoking in the UI stops a running job. Repeat after restart and with a legacy client. Automate the full BrokerHost → CLI pairing → MCP → UI → process flow in CI.

### v0.4 — PowerShell and process integration (M1)

- Ship a PowerShell 7 module for Windows, macOS and Linux. Provide `Get-CBServer`, `Get-CBProfile`, `Invoke-CBProcess` and `Revoke-CBAccess`.
- Keep ProcessEnv as the default. Write only the selected mapping into the new process environment. Avoid changes to the parent, user and system environments. Document descendant inheritance.
- Enable `Get-CBCredential` (PSCredential) and `Get-CBToken` (SecureString) only inside explicitly approved, registered script executions. Require separate permission for direct delivery. Bind the script version and allowed parameters to approval. No generic MCP getter. Add Windows notifications linking to pending requests.

**Exit test.** On each OS, exercise both object types using synthetic values. Verify isolation between concurrent jobs, denial after script changes, cancellation, descendant cleanup and absence of test values from MCP responses, transcripts, command lines and audit records in the fixtures.

### v0.5 — installation and operational readiness (M1)

- Deliver Windows installation, automatic startup and tray access first. Evaluate per-user startup versus a service with explicit identity and vault ownership. Package a macOS LaunchAgent and Linux systemd user unit.
- Verify startup, key-store access, update, rollback and uninstall on each OS. Keep headless Linux configuration explicit. Run the native key-store and UI integration checks on suitable hosts where CI lacks an interactive session.
- Publish a per-platform validation report and remaining limitations. Production readiness still requires the [production gate](THREAT-MODEL.md#production-profile-gate).

## M0 — completed foundation

- Domain model for resources, sessions, requests, grants and executions.
- MCP stdio adapter with no plaintext-secret getter.
- Local encrypted vault and temporary secret references.
- Approval UI + admin CLI.
- Per-profile approval rules and desktop notifications. See [policy matrix](APPROVALS.md).
- Cross-platform Windows/Linux/macOS bootstrap.
- Named Pipe / Unix-socket local RPC.
- DPAPI / Keychain / Secret Service master-key protection.
- OS-specific process launch profiles under one resource policy.
- CI matrix definition for all three target OSes.

## M1 — harden local identity and execution

- Registered client identity and token pairing (implemented).
- Normalize Windows OS identity to a SID and bind paired IDs to persisted OS peer identity (implemented).
- Reject unpaired IDs and revoke paired clients through the admin CLI (implemented).
- Separate stronger admin/approval identity path.
- Windows launcher shim assigned to a Job Object before target data (implemented). Separate workload identity remains open.
- Linux process groups (implemented). Add cgroup/systemd scope support.
- macOS process groups (implemented). Add sandbox controls.
- Versioned persistent session/request snapshot; active grants fail closed after restart (implemented).
- Durable lease/audit correlation and full orphan reconciliation remain open.

## M2 — first useful service connectors

Implement one typed read-only connector end-to-end before a generic proxy:

1. Artifactory artifact metadata/read.
2. GHES repository/release read.
3. TeamCity build/log read.

Each connector must declare its supported operations, target validation, credential requirements, revocation semantics and output filtering.

## M3 — SSH broker

- Registered host identity and pinned host key/CA.
- Non-interactive `ssh_execute` operation profiles.
- Separate capabilities for shell, SFTP, forwarding and agent forwarding.
- No generic unrestricted production shell as the default abstraction.
- Optional short-lived OpenSSH certificates when the environment supports an SSH CA.

## M4 — paired remote runner

- Explicit pairing ceremony.
- Mutual authenticated encrypted channel.
- Runner identity/capability registry.
- Broker-issued short-lived execution capability bound to resource/grant/target.
- Credential resolution at the runner where possible.
- Heartbeat, revocation and orphan cleanup.
- No remote generic command endpoint outside a registered process/operation profile.

## M5 — team / production profile

- External vault / issuer integrations.
- Strong user-presence approval.
- Role separation for user, approver and administrator.
- Persistent state with fail-closed restart semantics.
- Append-only remote audit sink.
- Signed policy/config versions.
- Security review and adversarial tests.
