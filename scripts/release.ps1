#requires -Version 5.1
[CmdletBinding()]
param(
    [ValidateSet('win-x64','win-arm64','linux-x64','linux-arm64','osx-x64','osx-arm64')]
    [string]$Runtime,
    [string]$Destination = (Join-Path $PSScriptRoot '../artifacts/releases'),
    [switch]$Verify
)
$ErrorActionPreference = 'Stop'
$desktop = $PSVersionTable.PSEdition -eq 'Desktop'
if ($desktop) {
    $hostRuntime = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
} else {
    $hostRuntime = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
if (!$Runtime) { $Runtime = $hostRuntime }
if ($Verify -and $desktop) {
    throw 'Package verification requires PowerShell 7. Omit -Verify to create the archive with PowerShell 5.1.'
}
if ($Verify -and $Runtime -ne $hostRuntime) {
    throw 'Package verification requires a matching host runtime.'
}
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$version = ([xml](Get-Content -Raw -LiteralPath "$root/Directory.Build.props")).Project.PropertyGroup.Version
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$name = "CredBroker-$version-$Runtime"
$extension = if ($Runtime.StartsWith('win-')) { 'zip' } else { 'tar.gz' }
$archive = Join-Path $destinationPath "$name.$extension"
if ((Test-Path -LiteralPath $archive) -or (Test-Path -LiteralPath "$archive.sha256")) {
    throw "Output already exists. Choose a new -Destination for $name."
}
if ($extension -eq 'tar.gz' -and ($desktop -or $IsWindows)) {
    throw 'Build Unix archives on Linux or macOS to preserve executable permissions.'
}
[IO.Directory]::CreateDirectory($destinationPath) | Out-Null
$stage = if ($desktop) {
    $path = Join-Path ([IO.Path]::GetTempPath()) ('credbroker-release-' + [guid]::NewGuid().ToString('N'))
    (New-Item -ItemType Directory -Path $path).FullName
} else {
    [IO.Directory]::CreateTempSubdirectory('credbroker-release-').FullName
}
Push-Location $root
try {
    $package = Join-Path $stage 'package'
    & ./scripts/packaging/package.ps1 -Destination $package -Version $version -Runtime $Runtime
    Copy-Item -LiteralPath docs/NASAZENI.md,docs/HOSTS.md,docs/BACKUPS.md,docs/CREDENTIALS.md,docs/POWERSHELL.md -Destination $package
    if ($Verify) { & ./tests/package.ps1 -Package (Join-Path $package $version) }
    $temp = Join-Path $stage "$name.$extension"
    if ($extension -eq 'zip') {
        [IO.Compression.ZipFile]::CreateFromDirectory($package, $temp)
    } else {
        tar -czf $temp -C $package manage.ps1 NASAZENI.md HOSTS.md BACKUPS.md CREDENTIALS.md POWERSHELL.md $version
        if ($LASTEXITCODE) { throw "tar failed ($LASTEXITCODE)." }
    }
    $hash = (Get-FileHash -LiteralPath $temp -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::Copy($temp, $archive, $false)
    Set-Content -LiteralPath "$archive.sha256" -Encoding ascii -Value "$hash  $name.$extension"
    Write-Host "Created $archive and $archive.sha256"
} finally {
    Pop-Location
    if ((Resolve-Path -LiteralPath $stage).Path -eq $stage -and
        (Split-Path $stage -Leaf) -like 'credbroker-release-*') {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
