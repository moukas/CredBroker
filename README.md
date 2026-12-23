# Credential Broker for LLM Agents — v0.3.0-rc.2

**Upgrade notice** — Review [credential migration](docs/CREDENTIALS.md) before deployment. Process delivery is blocked for OAuth, SSH keys, PEM, PFX and service account JSON. See [read-only TeamCity and Jira connectors](docs/CONNECTORS.md), [SSH and process restrictions](docs/SSH-ISOLATION.md), [external sources](docs/EXTERNAL-SOURCES.md) and [approval defaults](docs/APPROVALS.md).

**Windows:** Double-click [start.cmd](start.cmd) with the .NET 10 SDK and Go 1.25 or newer installed. It builds the solution, starts the broker and opens a desktop dashboard in WebView2. No local HTTP listener or system root certificate is required. Windows PowerShell 5.1 is sufficient. Keep the console open and use the notification area menu to pair clients or quit.

**Dashboard language** — Select **English** below **Nastavení** in the sidebar. Select **Čeština** below **Settings** to switch back. On small screens, open the navigation menu first. Switching reloads the view, so finish any unsaved edits first. The dashboard, native credential dialogs and Windows tray use the same preference in `CB_HOME/ui-language.txt` (`cs` by default, or `en`). Profile names, credential values and MCP identifiers stay unchanged.

To connect a credential to a paired client, open **＋ Add access** (**＋ Přidat přístup**) and follow the [access form guide](docs/CREDENTIALS.md).

Running `start.cmd` again restarts the source broker and dashboard before building. This ends active grants and broker-managed processes. Only Release executables from the same checkout and Windows session are targeted. Installed copies and separate MCP deployments are left alone. The diagnostic `start.cmd --check` refuses to interrupt a running source instance.

Manage stored credentials, expiry and rotation in the **Trezor** section. See the [vault guide](docs/CREDENTIALS.md).

A paired agent can [propose a vault change](docs/CREDENTIALS.md#návrhy-z-chatu) when it encounters a hardcoded token in a project, finds a dotenv key, or needs a new password. Approve the write in **Žádosti**. Leave `CB_EDIT_REGISTRY` unset for this workflow. Using the credential is a separate operation.

The source launcher uses the current user's vault and seeds `%LOCALAPPDATA%\CredentialBroker\config\resources.json` once. Set `CB_RESOURCE_CONFIG` to use an existing registry. For a disposable demo use [scripts/run-demo.cmd](scripts/run-demo.cmd).

[Schvalování, Windows Hello a oznámení](docs/APPROVALS.md) · [Typy údajů a předání do procesu](docs/CREDENTIALS.md) · [Nasazení na Windows a Linuxu](docs/NASAZENI.md) · [Rozhraní a UX review](docs/UX-REVIEW.md) · [Výsledky testů](VALIDATION.md)

Multiplatform foundation for a local credential broker that lets LLM agents use credentials without returning plaintext secrets into the model context.

The original architecture/design remains in `docs/Credential-Broker-navrh-v0.1.md`. v0.2 moves the prototype from a Windows-only spike to a Windows/Linux/macOS codebase while keeping the same security model: Broker Core is the authority; MCP is only an adapter; grants are scoped and time-limited; secrets are resolved only at the execution boundary.

## Encrypted backups

Open **Backups** in the desktop app. Manual exports, recovery, recipient changes and schedules require OS verification. Approving a schedule authorizes only the selected directory, recipients and frequency until restart or configuration change. See [backup and recovery instructions](docs/BACKUPS.md) for private key handling, recovery checks and limitations.

## Current architecture

See [MCP host setup](docs/HOSTS.md) for VS Code, Claude Code, OpenCode, GitHub Copilot SDK and custom integrations. For Codex, see [automatic thread binding](docs/CONVERSATIONS.md#codex-thread-binding) and the [isolated demo](docs/CODEX-DEMO.md).

See [conversation approvals](docs/CONVERSATIONS.md), the [MCP contract](docs/MCP-CONTRACT.md), [PowerShell](docs/POWERSHELL.md), [installation](docs/INSTALL.md) and the [roadmap](docs/ROADMAP.md).

```text
LLM / MCP host
    |
    | stdio MCP
    v
CredentialBroker.Mcp
    |
    | TLS over local RPC
    v
CredentialBroker.BrokerHost
    |
    +--> policy / sessions / requests / grants / leases
    +--> encrypted secret store
    +--> audit
    +--> local execution backend
    +--> future typed API / SSH / remote-runner backends

Approval UI / cbctl
    |
    +--> separate local admin RPC endpoint
```

The MCP surface intentionally has no `get_secret`, approval, policy-mutation or vault-export operation.

## Platform support

| Capability | Windows | Linux | macOS |
|---|---|---|---|
| Broker Core / MCP / CLI | yes | yes | yes |
| Local RPC | Named Pipe | Unix domain socket | Unix domain socket |
| Local RPC protection | current-user-only pipe | socket + runtime dir owner-only mode | socket + runtime dir owner-only mode |
| Vault encryption | AES-GCM | AES-GCM | AES-GCM |
| Master-key protection | DPAPI CurrentUser | Secret Service via `secret-tool` | Keychain via Security.framework |
| Headless fallback | passphrase | passphrase | passphrase |
| Process execution | prototype | prototype | prototype |
| Managed process containment | Windows Job Object | Unix process group; cgroups still open | Unix process group; sandbox still open |
| Desktop approvals | WebView2 | GTK 3 + WebKitGTK 4.1 + Python GI | WKWebView + Swift (untested) |

See `docs/MULTIPLATFORM.md` for details and caveats.

## Repository layout

See `docs/PROJECT-STRUCTURE.md`.

Main components:

- `CredentialBroker.Contracts` — public data contracts.
- `CredentialBroker.Core` — policy, sessions, grants, leases, process orchestration; no OS-specific transport or key protection.
- `CredentialBroker.Infrastructure` — encrypted vault, audit, resource loader, platform key-protection selection and prototype process runner.
- `CredentialBroker.Transport` — cross-platform local RPC transport.
- `CredentialBroker.BrokerHost` — composition root and public/admin RPC servers.
- `CredentialBroker.Mcp` — stdio MCP server.
- `CredentialBroker.Cli` — local administration CLI.
- `CredentialBroker.ApprovalUi` — desktop dashboard with native credential prompts.
- `CredentialBroker.SmokeTests` — dependency-free behavior tests.

## Requirements

- .NET 10 SDK and Go 1.25+ for building the bundled age helper. Release packages include the helper.
- Windows 10/11 or Windows Server, a current Linux distribution, or current macOS.
- Linux default vault protection requires Secret Service and `secret-tool` (`libsecret-tools` on many distributions). For headless Linux use the explicit passphrase mode described below.

No third-party MCP SDK is used in this prototype; the stdio adapter implements only the small JSON-RPC/MCP subset required by the project.

## Build

With the .NET 10 SDK and Go installed, Windows PowerShell 5.1 and CMD can both build Release. Run either command from the repository root.

```bat
scripts\build.cmd
```

In PowerShell use `./scripts/build.ps1`. The optional test switches exercise PowerShell 7 and require `pwsh` on PATH. End-to-end tests also need an unused broker endpoint.

```powershell
./scripts/build.ps1
./scripts/build.ps1 -Configuration Debug -Test
./scripts/build.ps1 -E2E
```

On Linux and macOS use the shell entry point.

```sh
./scripts/build.sh
./scripts/build.sh --debug --test
./scripts/build.sh --e2e
```

The end-to-end option includes smoke tests. [CI](.github/workflows/ci.yml) runs these scripts on Windows, Ubuntu and macOS.

### Windows demo

Double-click `scripts\run-demo.cmd` or run it from CMD. It builds the demo, starts a private broker and opens a local dashboard. Approve the sandbox request to check that a child process receives a synthetic API key, or deny it to skip execution. Press Enter after the decision to stop the services and remove temporary data. The demo times out after ten minutes. No PowerShell or real credentials are required.

Use `scripts\run-demo.cmd --check` for a noninteractive check. It verifies the pending request through the UI API and approves only its own disposable request.

### Build a distributable archive

Run `./scripts/release.ps1` to create the archive from Windows PowerShell 5.1. For installation tests use PowerShell 7 on the target OS.

```powershell
./scripts/release.ps1 -Verify
```

The script reads the version from `Directory.Build.props` and publishes a self-contained package for the host runtime. Use `-Runtime` to select a [supported target](docs/INSTALL.md). Run Unix packaging on a Unix filesystem. The optional `-Verify` checks installation, update, rollback, end-to-end execution and uninstall on a matching host.

Find the ZIP (Windows) or tar.gz (Unix) and its SHA-256 file in `artifacts/releases`. Existing archives are preserved. Use `-Destination` to choose another output directory for a repeat build.

## Runtime data directories

Override all defaults with `CB_HOME`.

Defaults:

```text
Windows: %LOCALAPPDATA%\CredentialBroker
Linux:   $XDG_DATA_HOME/credential-broker
         or ~/.local/share/credential-broker
macOS:   ~/Library/Application Support/CredentialBroker
```

## Vault key protection

Default `CB_KEY_PROTECTOR=auto` selects:

```text
Windows -> DPAPI CurrentUser
macOS   -> Keychain
Linux   -> Secret Service / secret-tool
```

For a headless machine where the desktop credential service is not available:

```sh
export CB_KEY_PROTECTOR=passphrase
export CB_VAULT_PASSPHRASE='injected-from-your-runtime-secret-store'
```

Do not put `CB_VAULT_PASSPHRASE` in the repository, ordinary shell profile, project `.env` file or agent prompt. This fallback is intended to be supplied by an external protected runtime mechanism.

Changing the key protector after a vault already exists will make the existing wrapped master key unreadable unless a migration/export flow is used. v0.2 deliberately fails closed instead of silently generating a new key.

## Run

Set `CB_ADMIN_TOKEN` to a random value of at least 32 characters for the broker and each admin client (cbctl and Approval UI). Supply it from a protected runtime secret source; keep it out of the repository, MCP environment, and shell profiles. The BrokerHost refuses to start without it.

Terminal 1 — broker:

```sh
dotnet run --project src/CredentialBroker.BrokerHost
```

Terminal 2 — approval UI:

```sh
dotnet run --project src/CredentialBroker.ApprovalUi
```

The UI opens its own window. Use **Nastavení → Zabezpečení** to test OS verification, enable it for opening the UI, editing credentials or pairing, and set a minimum approval level for each environment. Update all clients, including the MCP host, together. Older plaintext RPC clients cannot connect. Read the [security and deployment notes](docs/LOCAL-UI-SECURITY.md).

Pair the MCP identity once from the same OS account that will run MCP:

```sh
dotnet run --project src/CredentialBroker.Cli -- client pair my-local-agent
```

Copy the one-time `clientToken` into the MCP host's protected environment as `CB_CLIENT_TOKEN`, and set `CB_CLIENT_ID=my-local-agent`.

Terminal 3 / MCP host:

```sh
dotnet run --project src/CredentialBroker.Mcp
```

An example MCP configuration is in `examples/mcp-config.json`.

## Safe end-to-end demo

The demo resource has separate PowerShell and `/bin/sh` launch variants, so the same MCP sequence works on all three target platforms.

1. `session_open` with project `demo`.
2. `secret_generate` with `run_id = "run-001"`, `name = "db-password"`.
3. `access_request` for `local/demo/env-check`, operation `process.run`, delivery `ProcessEnv`.
4. LocalTest auto-policy returns a grant.
5. `process_run`, binding the generated secret reference to `DEMO_SECRET`.
6. Poll `execution_status`.

Each `ProcessEnv` grant authorizes one process execution attempt. A second `process_run` using the same grant is rejected, including when calls race.

The child process prints only `DEMO_SECRET is set`; it never intentionally prints the value. Exact-value redaction is also applied to captured stdout/stderr as a secondary safety control.

## Admin CLI

```sh
dotnet run --project src/CredentialBroker.Cli -- health
dotnet run --project src/CredentialBroker.Cli -- resources
dotnet run --project src/CredentialBroker.Cli -- pending
dotnet run --project src/CredentialBroker.Cli -- approve <request-id> 900
dotnet run --project src/CredentialBroker.Cli -- deny <request-id> "Not needed"
dotnet run --project src/CredentialBroker.Cli -- revoke <grant-id>
dotnet run --project src/CredentialBroker.Cli -- secret put ghes/dev/project-a/token project-a
dotnet run --project src/CredentialBroker.Cli -- client pair my-local-agent
dotnet run --project src/CredentialBroker.Cli -- client revoke my-local-agent
```

`secret put` reads the value interactively and refuses redirected stdin in this prototype.
Pairing prints a random client token once. Provide it to that MCP process as `CB_CLIENT_TOKEN` through the host's protected secret-injection mechanism. The client ID is bound to the OS peer identity that ran `client pair`; calls that change broker state are rejected until pairing succeeds. Only public RPC `health` is anonymous. MCP initialization, tool schemas and `broker_help` remain available without pairing.

## Multiplatform process profiles

A process resource contains one authorization identity but multiple OS launch definitions:

```json
{
  "id": "local/demo/env-check",
  "allowedOperations": ["process.run"],
  "allowedDeliveries": ["ProcessEnv"],
  "processProfile": {
    "platforms": {
      "windows": { "executable": "powershell.exe", "fixedArguments": [] },
      "linux":   { "executable": "/bin/sh", "fixedArguments": [] },
      "macos":   { "executable": "/bin/sh", "fixedArguments": [] }
    }
  }
}
```

The resource/environment/policy is authoritative; the agent does not choose which OS variant is used.

## Remote runner direction

v0.2 introduces the `IExecutionBackend` / execution-target boundary. It is intentionally not exposed as an insecure generic remote command service yet.

The intended future topology is:

```text
Mac/Windows/Linux machine running the LLM
             |
             v
      Credential Broker
             |
       authenticated channel
             |
             v
   paired execution runner
   (Windows/Linux/macOS)
```

This allows production credentials to be resolved and consumed on a dedicated runner instead of being delivered to the LLM workstation.

## Smoke tests

```sh
dotnet run --project tests/CredentialBroker.SmokeTests
```

The tests cover dev auto-grant, prod approval, principal binding, paired-client/admin-token authentication and revocation, concurrent idempotency, secret-reference collision handling and one-shot grant use, real child-process secret injection/redaction, descendant cleanup on completion/revoke, vault encryption, local RPC, expiry and OS-specific process-profile resolution.

## Shared SSH agent

Use [the SSH agent guide](docs/SSH-ISOLATION.md) to create a dedicated `ssh.agent` profile for Git, SCP or interactive OpenSSH. Start it with the paired CLI using `agent <resource-id> <environment> <project>`. The CLI prints the SSH_AUTH_SOCK path after OS authorization. The maximum lease is five minutes.

## Security status

This is still a **personal-development prototype**, not a production isolation boundary. Important remaining work includes:

- verified human presence and admin operation under a separate OS identity,
- Windows separate workload identity,
- Linux cgroups and macOS sandbox isolation,
- durable audit and full lease recovery (the local state snapshot preserves sessions/pending requests, while grants fail closed after restart),
- provider-side revocation beyond public OAuth refresh tokens,
- typed GHES and Artifactory connectors and wider coverage of TeamCity and Jira,
- authenticated paired remote runner,
- strong user-presence verification for sensitive approvals,
- remote append-only audit.

See `SECURITY.md`, `docs/THREAT-MODEL.md` and `docs/HARDENING-BACKLOG.md`.
