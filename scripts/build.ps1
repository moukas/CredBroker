$ErrorActionPreference = "Stop"
Push-Location (Join-Path $PSScriptRoot "..")
try {
    dotnet restore .\CredentialBroker.sln
    dotnet build .\CredentialBroker.sln -c Debug --no-restore
} finally {
    Pop-Location
}
