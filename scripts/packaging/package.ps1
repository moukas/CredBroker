param(
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+[a-zA-Z0-9.-]*$')][string]$Version,
    [Parameter(Mandatory)][ValidateSet('win-x64','win-arm64','linux-x64','linux-arm64','osx-x64','osx-arm64')][string]$Runtime
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$target = Join-Path ([IO.Path]::GetFullPath($Destination)) $Version
if (Test-Path -LiteralPath $target) { throw "Package already exists: $target" }
New-Item -ItemType Directory -Path $target | Out-Null
foreach ($component in @('BrokerHost','ApprovalUi','Cli','Mcp')) {
    $project = Join-Path $root "src/CredentialBroker.$component/CredentialBroker.$component.csproj"
    # The referenced shim also publishes separately below into its own runtime directory.
    $publishOptions = @()
    if ($component -eq 'BrokerHost') { $publishOptions += '-p:ErrorOnDuplicatePublishOutputFiles=false' }
    & dotnet publish $project -c Release -r $Runtime --self-contained true @publishOptions -o (Join-Path $target $component)
    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $component" }
}
& dotnet publish (Join-Path $root 'src/CredentialBroker.ProcessShim/CredentialBroker.ProcessShim.csproj') -c Release -r $Runtime --self-contained true -o (Join-Path $target 'BrokerHost/shim')
if ($LASTEXITCODE -ne 0) { throw 'Publish failed for the process shim.' }
Copy-Item -LiteralPath (Join-Path $root 'scripts/CredBroker') -Destination (Join-Path $target 'CredBroker') -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'runtime') -Destination (Join-Path $target 'runtime') -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'manage.ps1') -Destination (Join-Path ([IO.Path]::GetFullPath($Destination)) 'manage.ps1') -Force
Set-Content -LiteralPath (Join-Path $target 'package-version.txt') -Value $Version -Encoding utf8NoBOM
Set-Content -LiteralPath (Join-Path $target 'package-runtime.txt') -Value $Runtime -Encoding utf8NoBOM
