# Per-user installation

The package contains self-contained .NET executables for the selected OS and architecture. PowerShell 7 is required to manage packages and to run the Windows tray. Installations use the current user's identity and existing vault location. No administrator privileges are required. The installer does not configure a system service or change the vault.

## Build and install

From the repository root, build a package for the target platform. Choose a new version for each build.

```powershell
./scripts/packaging/package.ps1 -Destination ./artifacts -Version 0.3.0-rc.2 -Runtime win-x64
./scripts/packaging/manage.ps1 -Action Install -Root "$HOME/CredentialBroker-app" -Package ./artifacts/0.3.0-rc.2
```

Supported runtime identifiers are `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64` and `osx-arm64`. Build with the .NET SDK specified in `global.json`. Publishing may require access to runtime packs. Use a dedicated, user-private installation directory. The package is trusted executable code; verify its provenance before installing.

The package includes the process launcher in `BrokerHost/shim` and the PowerShell module in `CredBroker`. Development builds without the bundled launcher use the .NET 10 host.

The package destination also contains `manage.ps1`. Copy it together with the version directory to use the installer without a source checkout.

```powershell
./artifacts/manage.ps1 -Action Install -Root "$HOME/CredentialBroker-app" -Package ./artifacts/0.3.0-rc.2
```

The active version is recorded in `current`. Run the CLI or MCP executable from `versions/<version>/Cli` or `versions/<version>/Mcp` respectively. The installer seeds `config/resources.json` outside the version directories. The tray and broker wrapper use this registry by default. For a manually started broker, set `CB_RESOURCE_CONFIG` to its absolute path. An explicitly supplied value takes precedence.

```powershell
& "$HOME/CredentialBroker-app/tray.ps1" -Root "$HOME/CredentialBroker-app"
```

The tray starts the broker and approval UI, offers an Open approvals menu and displays a notification when requests are pending. Exit from the tray to stop its child processes. On macOS and Linux run `/bin/sh <install-root>/broker.sh` and start the approval UI executable from the active version in a separate session when approvals are needed. The UI opens its own desktop window. Windows needs WebView2 Runtime. Linux needs Python 3, PyGObject, GTK 3 and WebKitGTK 4.1. The experimental macOS host requires Swift and an interactive desktop.

## Runtime credentials and startup

The broker and approval UI require the same `CB_ADMIN_TOKEN` of at least 32 characters. On Windows the tray generates a strong, ephemeral token for its children when none is supplied. An explicitly supplied token is retained for compatible CLI administration. Manual startup and Unix startup require a token injected from a protected runtime secret source. Never place tokens in packages, startup files, command arguments or source control. The broker uses the platform key store by default. Windows uses DPAPI, macOS uses Keychain and Linux uses Secret Service. Headless Linux requires an available Secret Service or explicit `CB_KEY_PROTECTOR=passphrase` with `CB_VAULT_PASSPHRASE` supplied from a protected runtime source. Preserve the existing key-protector settings when updating.

Upgrade the broker, tray, UI, MCP and CLI together. Local RPC now requires TLS, with endpoint pins under the broker data or runtime directory. The tray uses inherited pipes for control and notifications. There is no production UI port.

Add `-Startup` to an initial install to create a per-user startup entry. Windows creates a sign-in shortcut for the tray, macOS creates a LaunchAgent for the broker, and Linux enables a systemd user unit for the broker. These entries take effect at the next sign-in or user-manager startup. Startup requires a suitable protected environment for the launched process. Desktop shortcuts and launchd/systemd do not automatically inherit variables from an interactive shell. Arrange runtime injection through your managed session or secret provider before enabling startup. No secret is written by the installer. On Linux the user systemd manager and a usable user session are required. A LaunchAgent or user unit starts only the broker; launch the UI separately with the matching admin token.

Windows per-user startup is the preferred initial deployment. A machine service would require a separately defined service identity, vault ownership and approval integration and is outside this package.

## Update and rollback

Stop the running tray or broker and UI before switching versions. Publish a new package and install it against the same root. Existing versions and the vault remain in place.

```powershell
./scripts/packaging/manage.ps1 -Action Install -Root "$HOME/CredentialBroker-app" -Package ./artifacts/0.3.0-rc.3
./scripts/packaging/manage.ps1 -Action Rollback -Root "$HOME/CredentialBroker-app"
```

Use `-Version 0.3.0-rc.2` to select an installed version explicitly. Restart after switching. Rollback changes the executable pointer only. State and vault compatibility must be checked before running an older version; back up protected data using your platform's approved procedure.

## Uninstall

Stop the tray and any manually started processes first. The installer removes its recorded startup entry and installed versions. It preserves the installation registry, broker data, vault and audit records. The remaining installation marker permits a later reinstall into the same directory.

```powershell
./scripts/packaging/manage.ps1 -Action Uninstall -Root "$HOME/CredentialBroker-app" -ConfirmRemoval
```

## Validation and limitations

The management workflow supports testing with a temporary root and synthetic package files without enabling startup. Native startup, key-store access, tray notifications and approval interaction require validation in an interactive session on each target OS. Packaging does not include code signing, notarization, a graphical installer or a privileged service. Startup entries rely on external runtime secret injection. The personal-development security limitations in [the threat model](THREAT-MODEL.md) still apply.

| Platform | Validation status |
| --- | --- |
| Windows | x64 package lifecycle and DPAPI tested. Sign-in startup and tray interaction remain pending. |
| macOS | LaunchAgent and Keychain integration require native validation. |
| Linux | Ubuntu x64 on WSL2 passed package lifecycle, isolated Secret Service and headless passphrase checks. User unit startup remains pending. |
