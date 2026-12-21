#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Test,
    [switch]$E2E
)
$ErrorActionPreference = 'Stop'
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
    if ($E2E) { & ./tests/e2e.ps1 -Configuration $Configuration }
} finally {
    Pop-Location
}
