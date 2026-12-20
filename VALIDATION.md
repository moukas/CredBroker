# Validation — v0.3.0-rc.1, 2026-12-20

| Local environment | Release build | Automated scenarios | End-to-end vault modes |
|---|---|---|---|
| Windows x64, SDK 10.0.401, PowerShell 7.7.0 | 0 warnings, 0 errors | 60/60 | DPAPI and passphrase |
| Ubuntu 24.04 x64 under WSL2, SDK 10.0.115, PowerShell 7.7.1 | 0 warnings, 0 errors | 59/59 | GNOME Secret Service and passphrase |

The extra Windows scenario exercises DPAPI. PowerShell is mandatory for the suite. Tests use synthetic data, temporary broker homes and temporary registry copies. WSL builds run from the Linux filesystem in a private copy without Windows bin/obj directories.

## Release candidate checks

- The in-process suite sent 96 requests from 24 clients sharing one retry key. Each client received one distinct grant. Another test submitted 32 conflicting retries and accepted exactly one payload variant. A single session exercised 64 independent grants and executions with a test runner.
- Tests pause metadata lookup during rotation and check release, expiry and client revocation during execution. Unaffected clients retain their grants.
- The [Edge review](docs/UX-REVIEW.md) used six pending requests. Two tabs attempted opposing decisions on the same request. The stale submission received HTTP 409 and the next request remained untouched.
- Both self-contained x64 packages passed the installation suite. Windows also exercised tray startup and health checks in check mode. Interactive pairing from the notification area remains a manual check.

## Findings and coverage

- A waiting request previously outlived its credential in the approval queue. Sweeping, status checks and restart recovery now apply the credential deadline as well as session expiry.
- When one secret was a prefix of another, redaction could expose the longer value's suffix. Longer values now take precedence. This checks exact matches only.
- An actual Edge form submission produced HTTP 403 under the previous no-referrer policy. The UI now retains the origin for same-origin submissions. Separate tests check that null, missing and foreign origins, cross-site requests and incorrect CSRF tokens still fail.
- The access suite covers 32 simultaneous retries, competing decisions, grant consumption, session isolation, deadline ceilings, registry changes, revocation during execution, environment separation, process tree cleanup and bounded output.
- Storage checks exercise private Unix modes, invalid and oversized snapshots, atomic reopen, duplicate references, authenticated metadata, migration compatibility, wrong passphrases, client registration and instance locking.
- The integration test starts real BrokerHost, CLI, MCP and ApprovalUi processes. It checks two isolated scopes on one client, PowerShell discovery, UI import, approval, use, revocation, online configuration changes, stale revision rejection and restart. A fresh approved run after restart exercises decryption of the same stored credential. A synthetic marker is checked against MCP responses, dashboard, pending API and audit output.
- The browser suite uses a disposable Edge profile, checks 1280 and 390 pixel viewports and submits approval and revocation forms. The package suite installs into a temporary path with spaces, switches to a synthetic update, rolls back, runs the installed application and uninstalls while preserving an unmanaged file.

## Reproduction

Run in PowerShell 7 with the .NET 10 SDK and an unused broker endpoint. For a WSL run, use native Linux dotnet and pwsh on PATH. The optional Windows browser test requires Python 3, Playwright and Edge. The Linux native key-store check requires dbus-run-session, gnome-keyring-daemon and secret-tool. It creates a private bus and temporary HOME.

```powershell
dotnet build CredentialBroker.sln -c Release -m:1
dotnet run --project tests/CredentialBroker.SmokeTests -c Release --no-build
./tests/e2e.ps1
if ($IsWindows) { ./tests/e2e.ps1 -Protector dpapi -Browser }
if ($IsLinux) { bash tests/linux-secret-service.sh }
```

For a published package, run `./tests/package.ps1 -Package <version-directory>` on the matching OS and architecture. Add `-Browser` on Windows for real form submissions. See [installation](docs/INSTALL.md).

## Limits

Local runs cover Windows and WSL2 Ubuntu x64. macOS, native Linux desktop login, ARM64, sign-in startup, interactive tray notifications, external provider revocation, real chat-host attestation and independent human approval were not exercised. CI is configured separately. These checks do not certify production isolation.

---

# Validation report — v0.2

Validation performed on Windows 11 with .NET SDK 10.0.401 on 2026-09-28.

## Passed

- `dotnet build CredentialBroker.sln -c Release --no-restore` completed with zero warnings and zero errors after persistent state was wired into BrokerHost.
- `dotnet run --project tests/CredentialBroker.SmokeTests -c Release` passed all 18 smoke scenarios, including restart recovery, pending approval preservation, idempotency replay, and fail-closed handling of old grants.
- Scenarios include paired-token persistence/peer binding/revocation, admin-token enforcement at the dispatcher, client revocation invalidating sessions/grants, concurrent one-shot grant use, idempotency and secret-reference collision handling, real child-process secret injection/redaction and descendant cleanup, encrypted-vault round trip, and local RPC rejection of unpaired/incorrect-token clients.
- A live end-to-end run started the built BrokerHost in an isolated temporary home, paired a client through the built CLI, called resource/session/secret/access/process/status tools through the built MCP stdio adapter, observed the registered process receive a secret reference and report only that it was set, then verified a production request remained pending until the admin CLI approved it.

## Platform limits

The build and real-process scenarios were run on Windows only. Linux and macOS execution still depend on the configured CI matrix and have not been independently exercised in this environment.

The repository includes `.github/workflows/ci.yml` to build and run the smoke tests on:

- `windows-latest`
- `ubuntu-latest`
- `macos-latest`

Repeat locally with:

```sh
dotnet restore CredentialBroker.sln
dotnet build CredentialBroker.sln -c Release --no-restore
dotnet run --project tests/CredentialBroker.SmokeTests -c Release --no-build
```
