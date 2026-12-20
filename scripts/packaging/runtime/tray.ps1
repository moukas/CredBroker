param([Parameter(Mandatory)][string]$Root)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows only' }
$version = (Get-Content -LiteralPath (Join-Path $Root 'current') -Raw).Trim()
if ($version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+[a-zA-Z0-9.-]*$') { throw 'Invalid version' }
if (-not $env:CB_ADMIN_TOKEN -or $env:CB_ADMIN_TOKEN.Length -lt 32) { throw 'Protected runtime must supply CB_ADMIN_TOKEN.' }
$dir = Join-Path $Root "versions/$version"
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$broker = $null
$ui = $null
$timer = $null
$tray = New-Object System.Windows.Forms.NotifyIcon
$tray.Icon = [Drawing.SystemIcons]::Application
$tray.Text = 'Credential Broker'
$menu = New-Object System.Windows.Forms.ContextMenuStrip
$null = $menu.Items.Add('Open approvals', $null, { Start-Process 'http://127.0.0.1:17643/' })
$null = $menu.Items.Add('Exit', $null, { [System.Windows.Forms.Application]::Exit() })
$tray.ContextMenuStrip = $menu
$tray.Add_DoubleClick({ Start-Process 'http://127.0.0.1:17643/' })
try {
    $broker = Start-Process (Join-Path $dir 'BrokerHost/CredentialBroker.BrokerHost.exe') -WorkingDirectory $dir -WindowStyle Hidden -PassThru
    $ui = Start-Process (Join-Path $dir 'ApprovalUi/CredentialBroker.ApprovalUi.exe') -WorkingDirectory $dir -WindowStyle Hidden -PassThru
    $tray.Visible = $true
    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = 5000
    $script:lastPending = ''
    $timer.Add_Tick({
        if ($broker.HasExited -or $ui.HasExited) { [System.Windows.Forms.Application]::Exit(); return }
        try {
            $pending = Invoke-RestMethod 'http://127.0.0.1:17643/api/pending' -TimeoutSec 2
            $ids = (@($pending | ForEach-Object { $_.requestId } | Sort-Object) -join ',')
            if ($ids -and $ids -ne $script:lastPending) {
                $tray.ShowBalloonTip(5000, 'Credential Broker', 'Access requests are pending. Open approvals from the tray.', [System.Windows.Forms.ToolTipIcon]::Info)
            }
            $script:lastPending = $ids
        } catch { }
    })
    $timer.Start()
    [System.Windows.Forms.Application]::Run()
} finally {
    if ($timer) { $timer.Dispose() }
    $tray.Dispose()
    $menu.Dispose()
    foreach ($process in @($ui, $broker)) {
        if ($process -and -not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
        if ($process) { $process.Dispose() }
    }
}
