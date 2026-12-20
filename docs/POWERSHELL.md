# PowerShell 7 module

Import `scripts/CredBroker/CredBroker.psm1` in PowerShell 7 on Windows, macOS or Linux. Set `CB_CLI_PATH` to the installed CredentialBroker.Cli executable or DLL, or put the executable on PATH. Configure `CB_CLIENT_ID` and `CB_CLIENT_TOKEN` for a paired client before use. Keep the token out of command history and logs.

```powershell
Import-Module ./scripts/CredBroker/CredBroker.psm1
Get-CBServer
Get-CBProfile -ServerId demo
Invoke-CBProcess -ProfileId 'local/demo/env-check' -Project demo
```

Discovery is filtered by the paired caller. `Invoke-CBProcess` requests one-shot ProcessEnv access, waits for approval and execution, then closes the session. Use `-TtlSeconds` for the requested lifetime and `-WaitSeconds` for the total wait limit. Timeout closes the session and stops its managed work. The registered profile controls the executable and environment mappings. The result contains broker-redacted output. Environment variables can be inherited by descendants.

`Revoke-CBAccess -AccessId <grant-or-consent-id>` releases access. Use `-WhatIf` to preview.

## Approved script delivery

`Get-CBToken` returns a SecureString and `Get-CBCredential` returns a PSCredential inside a script launched with the corresponding approved delivery mode. The functions consume `CB_SCRIPT_MODE` and the associated `CB_SCRIPT_TOKEN`, or `CB_SCRIPT_USERNAME` and `CB_SCRIPT_PASSWORD`, from the current process environment. They remove those variables before returning. Do not log, print or pass the returned values to child processes.

These functions do not establish trust by themselves. The broker must authorize the registered script and delivery. A workload receiving a credential can copy it. Use synthetic values for testing.

### Register a script

Use a separate profile with manual approval and ProcessEnv delivery. Set `processProfile.scriptMode` to `Token` or `Credential`. The latter requires two vault references. This example shows a Windows process profile. Replace the digest with the output of `(Get-FileHash -LiteralPath C:/Approved/Read.ps1 -Algorithm SHA256).Hash`.

```json
{
  "scriptMode": "Credential",
  "platforms": {
    "windows": {
      "executable": "C:/Program Files/PowerShell/7/pwsh.exe",
      "fixedArguments": ["-NoProfile", "-NonInteractive", "-File", "C:/Approved/Read.ps1"],
      "scriptSha256": "REPLACE_WITH_64_HEX_DIGITS"
    }
  },
  "staticSecretBindings": {
    "CB_SCRIPT_USERNAME": "demo/reader/user",
    "CB_SCRIPT_PASSWORD": "demo/reader/password"
  }
}
```

For Token use only the binding `CB_SCRIPT_TOKEN`. Use absolute paths to trusted pwsh and UTF-8 scripts. The broker executes the verified bytes using EncodedCommand, so file-specific variables such as PSScriptRoot are unavailable and OS command-length limits apply. Keep the script short, use an absolute module path and protect the interpreter, module and dependencies separately. Only the entry script is pinned. Script source must contain no secrets. A changed script requires a new profile digest and new approval.
