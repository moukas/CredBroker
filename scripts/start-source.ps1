#requires -Version 5.1
param([switch]$Check)
$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath (Join-Path $PSScriptRoot '..')).FullName
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId

function Get-SourceProcess([string]$Component) {
    $name = "CredentialBroker.$Component"
    $expected = Join-Path $root "src\$name\bin\Release\net10.0\$name.exe"
    foreach ($process in [Diagnostics.Process]::GetProcessesByName($name)) {
        try {
            # Pin the handle before checking the executable so a reused PID cannot be targeted.
            $null = $process.Handle
            if ($process.SessionId -eq $session -and $process.MainModule.FileName -eq $expected) {
                $process
            } else { $process.Dispose() }
        } catch { $process.Dispose() }
    }
}

function Stop-SourceInstance {
    $children = @(Get-SourceProcess 'ApprovalUi'; Get-SourceProcess 'BrokerHost')
    try {
        if (!$children.Count) { return }
        if ($Check) { throw 'Source instance running. Use start.cmd without --check to restart it.' }
        Write-Host 'Restarting Credential Broker from this checkout...'
        foreach ($child in $children) {
            if ($child.HasExited) { continue }
            $stop = $null
            if ([Threading.EventWaitHandle]::TryOpenExisting("CredBroker-TrayStop-$($child.Id)", [ref]$stop)) {
                try { $null = $stop.Set() } finally { $stop.Dispose() }
                if (!$child.WaitForExit(10000)) { throw 'Tray is busy. Close any open pairing dialog and retry.' }
                continue
            }
            # Older launchers watch the UI process and tear down the broker when it exits.
            if ($child.ProcessName -eq 'CredentialBroker.BrokerHost' -and $child.WaitForExit(2500)) { continue }
            if (!$child.HasExited) {
                try { $child.Kill() } catch { if (!$child.HasExited) { throw } }
            }
            if (!$child.WaitForExit(10000)) { throw "Unable to release $($child.ProcessName)." }
        }
    } finally { foreach ($child in $children) { $child.Dispose() } }
}

# Serialize double clicks during build and startup, but allow a later launch to request a restart.
$hash = [Security.Cryptography.SHA256]::Create()
try { $key = [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($root.ToUpperInvariant()))) }
finally { $hash.Dispose() }
$startup = [Threading.Mutex]::new($false, "CredBroker-Startup-$key")
try {
    try { $owned = $startup.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
    if (!$owned) { throw 'Credential Broker is already starting.' }
    Stop-SourceInstance
    & (Join-Path $PSScriptRoot 'build.cmd') --nologo -v:q
    if ($LASTEXITCODE) { throw 'Build failed.' }
    & (Join-Path $PSScriptRoot 'packaging\runtime\tray.ps1') -Root $root -FromSource -Check:$Check -StartupMutex $startup
} finally {
    if ($owned) {
        try { $startup.ReleaseMutex() } catch [System.ApplicationException] { } # Released when ready.
    }
    $startup.Dispose()
}
