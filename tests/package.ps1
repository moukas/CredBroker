#requires -Version 7.0
# Run against a trusted package for the current host. Never configure startup.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Package, [switch]$Browser)
$ErrorActionPreference = 'Stop'
$packagePath = (Resolve-Path -LiteralPath $Package).Path
$manage = Join-Path $PSScriptRoot '../scripts/packaging/manage.ps1'
$version = (Get-Content -LiteralPath (Join-Path $packagePath 'package-version.txt') -Raw).Trim()
$temp = [IO.Directory]::CreateTempSubdirectory('cb-package-').FullName
$root = Join-Path $temp 'installation with spaces'
function Assert-ActiveVersion([string]$Expected) {
    $current = (Get-Content -LiteralPath (Join-Path $root 'current') -Raw).Trim()
    if ($current -cne $Expected) { throw "Expected $Expected, got $current." }
    if (Test-Path -LiteralPath (Join-Path $root '.startup-entry')) { throw 'Unexpected startup configuration.' }
}
try {
    & $manage -Action Install -Root $root -Package $packagePath
    Assert-ActiveVersion $version
    $installed = Join-Path $root "versions/$version"
    $shim = Join-Path $installed 'BrokerHost/shim/CredentialBroker.ProcessShim'
    if ($IsWindows) { $shim += '.exe' }
    if (!(Test-Path -LiteralPath $shim -PathType Leaf)) { throw 'Missing launcher.' }
    if (!$IsWindows) {
        & /usr/bin/test -x $shim
        if ($LASTEXITCODE) { throw 'Launcher lacks execute permission.' }
    }
    # Use the installed package as the source for a second version without modifying the input.
    $manifest = Join-Path $installed 'package-version.txt'
    try {
        Set-Content -LiteralPath $manifest -Value "$version.test"
        & $manage -Action Install -Root $root -Package $installed
        Assert-ActiveVersion "$version.test"
    } finally { Set-Content -LiteralPath $manifest -Value $version }
    & $manage -Action Rollback -Root $root
    Assert-ActiveVersion $version
    & (Join-Path $PSScriptRoot 'e2e.ps1') -Package $installed -Browser:$Browser
    $sentinel = Join-Path $root 'unmanaged.txt'
    Set-Content -LiteralPath $sentinel -Value 'preserve'
    & $manage -Action Uninstall -Root $root -ConfirmRemoval
    if ((Test-Path -LiteralPath $installed) -or !(Test-Path -LiteralPath $sentinel)) {
        throw 'Uninstall did not preserve the expected files.'
    }
    Write-Host 'PASS isolated install, synthetic update, rollback, installed end-to-end run and uninstall'
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ($resolved -eq [IO.Path]::GetFullPath($temp) -and (Split-Path $resolved -Leaf) -like 'cb-package-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
