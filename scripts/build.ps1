#requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Test,
    [switch]$E2E
)
$ErrorActionPreference = 'Stop'
if ($Test -or $E2E) {
    if (!(Get-Command pwsh -CommandType Application -ErrorAction SilentlyContinue)) {
        throw 'The test suite exercises PowerShell 7. Run build.ps1 without test switches to build with Windows PowerShell 5.1.'
    }
}
Push-Location (Join-Path $PSScriptRoot '..')
try {
    dotnet restore CredentialBroker.sln
    if ($LASTEXITCODE) { throw "Restore failed ($LASTEXITCODE)." }
    dotnet build CredentialBroker.sln -c $Configuration --no-restore
    if ($LASTEXITCODE) { throw "Build failed ($LASTEXITCODE)." }
    if ($Test -or $E2E) {
        dotnet run --project tests/CredentialBroker.SmokeTests -c $Configuration --no-build
        if ($LASTEXITCODE) { throw "Smoke tests failed ($LASTEXITCODE)." }
    }
    if ($E2E) {
        & pwsh -NoLogo -NoProfile -File ./tests/e2e.ps1 -Configuration $Configuration
        if ($LASTEXITCODE) { throw "End-to-end tests failed ($LASTEXITCODE)." }
    }
} finally {
    Pop-Location
}
