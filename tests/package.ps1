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
    $registry = Join-Path $root 'config/resources.json'
    if (!(Test-Path -LiteralPath $registry)) { throw 'Missing persistent registry.' }
    $original = Get-Content -Raw -LiteralPath $registry
    Set-Content -LiteralPath $registry -Value (" " + $original) -NoNewline
    $digest = (Get-FileHash -LiteralPath $registry).Hash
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
    if ((Get-FileHash -LiteralPath $registry).Hash -ne $digest) { throw 'Rollback overwrote the custom registry.' }
    & (Join-Path $PSScriptRoot 'e2e.ps1') -Package $installed -Browser:$Browser
    if ($IsWindows) {
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $listener.Start()
        $port = $listener.LocalEndpoint.Port
        $listener.Stop()
        $info = [Diagnostics.ProcessStartInfo]::new((Get-Command pwsh).Source)
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.Environment['CB_HOME'] = Join-Path $temp 'data'
        $info.Environment['CB_UI_PORT'] = [string]$port
        $info.Environment['CB_KEY_PROTECTOR'] = 'dpapi'
        foreach ($name in 'CB_RESOURCE_CONFIG','CB_ADMIN_TOKEN','CB_VAULT_PASSPHRASE') { $null = $info.Environment.Remove($name) }
        foreach ($arg in '-NoProfile','-File',(Join-Path $root 'tray.ps1'),'-Root',$root,'-Check') { $info.ArgumentList.Add($arg) }
        $proc = [Diagnostics.Process]::Start($info)
        try {
            if (!$proc.WaitForExit(45000)) { $proc.Kill($true); throw 'Tray timed out.' }
            if ($proc.ExitCode -ne 0) { throw 'Tray startup failed.' }
            Write-Host 'PASS tray startup in isolated home'
        } finally { $proc.Dispose() }
    }
    $sentinel = Join-Path $root 'unmanaged.txt'
    Set-Content -LiteralPath $sentinel -Value 'preserve'
    & $manage -Action Uninstall -Root $root -ConfirmRemoval
    if ((Test-Path -LiteralPath $installed) -or !(Test-Path -LiteralPath $sentinel)) {
        throw 'Uninstall did not preserve the expected files.'
    }
    if ((Get-FileHash -LiteralPath $registry).Hash -ne $digest) { throw 'Uninstall removed the registry.' }
    Write-Host 'PASS isolated install, synthetic update, rollback, installed end-to-end run and uninstall'
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ($resolved -eq [IO.Path]::GetFullPath($temp) -and (Split-Path $resolved -Leaf) -like 'cb-package-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
