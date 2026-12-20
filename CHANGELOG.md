# Changelog

## 0.3.0-rc.2

- Store 11 typed credentials as complete encrypted records. Rotate related fields together.
- Add typed dashboard imports, profile editing and MCP discovery of field names and delivery.
- Check every delivered value in real processes after import and restart, including typed PowerShell objects.
- Support isolated Windows named pipes for the project Codex demo.

## 0.3.0-rc.1

- Add a Czech approval queue with live updates, environment filters, conflict feedback and a profile editor.
- Reject stale credential reads during rotation and test concurrent requests, revocation and expiry.
- Add Windows tray pairing, per-run administration tokens and a persistent installation registry.
- Verify Windows and Linux x64 package upgrades and rollback. See [deployment](docs/NASAZENI.md).

## 0.3.0 preview

- Add per-conversation credentials for isolated MCP processes and a one-use fallback for shared clients.
- Add servers, scoped profiles, Sandbox, filtered discovery, help, retry-safe consent execution and revocation.
- Add the administration dashboard, vault import, rotation, audit summaries and opt-in versioned registry editing.
- Add a PowerShell 7 module, pinned script delivery and per-user packaging with a bundled launcher.
- Require pairing for public resource discovery. Recreate generated secrets from older sessions.

## Earlier unreleased work

- Atomically consume each ProcessEnv process grant for one execution attempt.
- Normalize Windows local RPC peers to SIDs and require persistent paired-client tokens for stateful public RPC calls.
- Add client pairing and revocation to cbctl; bind each registration to the pairing OS peer.
- Require a separate `CB_ADMIN_TOKEN` for all admin RPC and protect approval forms with same-origin, CSRF and browser security headers.
- Add a launch shim assigned to Windows Job Objects before target data, plus Unix process-group cleanup on revoke and normal completion.
- Make concurrent access requests with the same idempotency key return one request and grant.
- Make generated-secret reference creation atomic to prevent concurrent overwrites.
- Close a process-start cancellation race and exercise real process delivery, redaction and revocation scenarios.
- Persist bounded session/request snapshots atomically; preserve pending approvals and idempotency hashes while cancelling previously approved requests and never restoring grants after broker restart.
- Validate the built BrokerHost → CLI pairing → MCP → real process → admin approval flow end to end.
- Fix approval UI HTML rendering so the solution builds successfully.

## 0.2.0 — multiplatform foundation

- Replaced Windows-only transport project with cross-platform local RPC transport.
- Added Windows Named Pipe and Unix domain socket backends.
- Added current-user-only Windows pipe mode and owner-only Unix socket mode.
- Reworked vault master-key protection behind `IKeyProtector`.
- Added Windows DPAPI, macOS Keychain and Linux Secret Service protectors.
- Added explicit headless passphrase fallback.
- Changed process resources to OS-specific launch variants under one resource policy.
- Added cross-platform environment baseline for spawned processes.
- Added resource configuration validation.
- Added remote execution target/backend contracts.
- Added cross-platform shell scripts.
- Added Windows/Linux/macOS GitHub Actions matrix.
- Extended smoke tests with encrypted-vault persistence and real local-RPC round trip.
- Updated architecture, security and roadmap documentation.

## 0.1.0 — initial Windows-first spike

- Broker Core, MCP adapter, approval UI, CLI, local encrypted vault, grants/sessions, process ENV injection and smoke tests.
