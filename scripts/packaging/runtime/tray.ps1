param([Parameter(Mandatory)][string]$Root, [switch]$Check)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows only' }
$Root = [IO.Path]::GetFullPath($Root)
$version = (Get-Content -LiteralPath (Join-Path $Root 'current') -Raw).Trim()
if ($version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+[a-zA-Z0-9.-]*$') { throw 'Invalid version' }
$dir = Join-Path $Root "versions/$version"
$port = 17643
if ($env:CB_UI_PORT) {
    if (-not [int]::TryParse($env:CB_UI_PORT, [ref]$port) -or $port -lt 1 -or $port -gt 65535) { throw 'Invalid CB_UI_PORT.' }
}
$url = "http://127.0.0.1:$port/"
$token = $env:CB_ADMIN_TOKEN
if ([string]::IsNullOrWhiteSpace($token)) {
    $token = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
} elseif ($token.Length -lt 32) { throw 'CB_ADMIN_TOKEN must contain at least 32 characters.' }
function Start-TrayChild([string]$Executable) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.WorkingDirectory = $dir
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.Environment['CB_ADMIN_TOKEN'] = $token
    if ([string]::IsNullOrWhiteSpace($env:CB_RESOURCE_CONFIG)) {
        $start.Environment['CB_RESOURCE_CONFIG'] = Join-Path $Root 'config/resources.json'
    }
    return [Diagnostics.Process]::Start($start)
}
function Invoke-ClientPairing([string]$ClientId, [string]$Conversation) {
    if ($ClientId -cnotmatch '^[A-Za-z0-9._-]{1,80}$' -or ($Conversation -and $Conversation -cnotmatch '^[A-Za-z0-9._-]{1,80}$')) {
        throw 'ID musí mít 1 až 80 znaků. Použijte písmena bez diakritiky, číslice, tečku, podtržítko nebo pomlčku.'
    }
    $start = [Diagnostics.ProcessStartInfo]::new((Join-Path $dir 'Cli/CredentialBroker.Cli.exe'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['CB_ADMIN_TOKEN'] = $token
    $start.ArgumentList.Add('client')
    $start.ArgumentList.Add($(if ($Conversation) { 'bind' } else { 'pair' }))
    $start.ArgumentList.Add($ClientId)
    if ($Conversation) { $start.ArgumentList.Add($Conversation) }
    $cli = [Diagnostics.Process]::Start($start)
    try {
        $json = $cli.StandardOutput.ReadToEndAsync()
        $errorText = $cli.StandardError.ReadToEndAsync()
        if (!$cli.WaitForExit(10000)) { $cli.Kill(); throw 'Broker neodpověděl včas.' }
        if ($cli.ExitCode -ne 0) {
            if ($errorText.Result -match 'client_already_paired') { throw 'Tento klient je již spárován. Pro nový token nejprve zrušte jeho párování v sekci Klienti.' }
            if ($errorText.Result -match 'client_not_paired') { throw 'Nejdříve spárujte klienta bez ID konverzace.' }
            throw 'Vydání tokenu se nezdařilo. Zkontrolujte připojení k brokeru.'
        }
        return ($json.Result | ConvertFrom-Json).clientToken
    } finally { $cli.Dispose() }
}

function Show-PairingDialog {
    $form = [Windows.Forms.Form]::new()
    $form.Text = 'Credential Broker · Přidat klienta'
    $form.Font = [Drawing.Font]::new('Segoe UI', 10)
    $form.FormBorderStyle = 'FixedDialog'
    $form.StartPosition = 'CenterScreen'
    $form.MaximizeBox = $false
    $form.ClientSize = [Drawing.Size]::new(510,365)
    $form.AutoScaleMode = 'Dpi'
    function Add-PairField([string]$Kind,[string]$Label,[int]$Top,[int]$Height) {
        $item = New-Object "System.Windows.Forms.$Kind"
        $item.Text = $Label
        $item.SetBounds(20,$Top,470,$Height)
        $form.Controls.Add($item)
        return $item
    }
    $null = Add-PairField Label 'ID klienta pro CB_CLIENT_ID' 18 24
    $client = Add-PairField TextBox '' 43 29
    $null = Add-PairField Label 'ID konverzace (při prvním párování nechte prázdné)' 85 24
    $conversation = Add-PairField TextBox '' 110 29
    $issue = Add-PairField Button 'Vydat token pro klienta' 150 36
    $null = Add-PairField Label 'CB_CLIENT_TOKEN · uložte do chráněného prostředí MCP' 204 24
    $result = Add-PairField TextBox '' 230 29
    $result.ReadOnly = $true
    $result.UseSystemPasswordChar = $true
    $show = Add-PairField CheckBox 'Zobrazit token do zavření okna' 263 28
    $show.Add_CheckedChanged({ $result.UseSystemPasswordChar = !$show.Checked })
    $notice = Add-PairField Label 'Pro opakované povolení otevřete dialog znovu a vyplňte ID konverzace. Každý token patří jediné instanci MCP.' 306 53
    $issue.Add_Click({
        try {
            $result.Text = Invoke-ClientPairing $client.Text.Trim() $conversation.Text.Trim()
            $client.ReadOnly = $conversation.ReadOnly = $true
            $issue.Enabled = $false
            $notice.Text = 'Token byl vydán. Po zavření okna jej už nelze znovu zobrazit. Nevkládejte jej do konverzace.'
        } catch { $notice.Text = $_.Exception.Message }
    })
    try { $null = $form.ShowDialog() }
    finally { $result.Clear(); $form.Dispose() }
}
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$broker = $null
$ui = $null
$timer = $null
$tray = New-Object System.Windows.Forms.NotifyIcon
$tray.Icon = [Drawing.SystemIcons]::Application
$tray.Text = 'Credential Broker'
$menu = New-Object System.Windows.Forms.ContextMenuStrip
$null = $menu.Items.Add('Otevřít správu', $null, { Start-Process $url })
$null = $menu.Items.Add('Spárovat klienta nebo konverzaci', $null, { Show-PairingDialog })
$null = $menu.Items.Add('Ukončit', $null, { [System.Windows.Forms.Application]::Exit() })
$tray.ContextMenuStrip = $menu
$tray.Add_DoubleClick({ Start-Process $url })
try {
    $broker = Start-TrayChild (Join-Path $dir 'BrokerHost/CredentialBroker.BrokerHost.exe')
    $ui = Start-TrayChild (Join-Path $dir 'ApprovalUi/CredentialBroker.ApprovalUi.exe')
    if ($Check) {
        $ready = $false
        for ($i=0; $i -lt 50; $i++) {
            if ($broker.HasExited -or $ui.HasExited) { throw 'Broker or UI stopped during startup.' }
            try {
                $page = Invoke-WebRequest $url -TimeoutSec 3
                if ($page.Content.Contains('id="queue"')) { $ready = $true; break }
            } catch { Start-Sleep -Milliseconds 200 }
        }
        if (!$ready) { throw 'Tray health check failed.' }
        Write-Host 'PASS tray startup, private admin token and dashboard'
        return
    }
    $tray.Visible = $true
    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = 5000
    $script:lastPending = ''
    $timer.Add_Tick({
        if ($broker.HasExited -or $ui.HasExited) {
            $tray.ShowBalloonTip(5000, 'Credential Broker', 'Broker nebo správa byla ukončena. Zkontrolujte konfiguraci.', [System.Windows.Forms.ToolTipIcon]::Error)
            [System.Windows.Forms.Application]::Exit()
            return
        }
        try {
            $pending = Invoke-RestMethod ($url + 'api/pending') -TimeoutSec 2
            $ids = (@($pending | ForEach-Object { $_.requestId } | Sort-Object) -join ',')
            if ($ids -and $ids -ne $script:lastPending) {
                $tray.ShowBalloonTip(5000, 'Credential Broker', 'Čekají žádosti o přístup. Otevřete správu kliknutím na oznámení.', [System.Windows.Forms.ToolTipIcon]::Info)
            }
            $script:lastPending = $ids
        } catch { }
    })
    $tray.Add_BalloonTipClicked({ Start-Process $url })
    $timer.Start()
    [System.Windows.Forms.Application]::Run()
} finally {
    $token = $null
    if ($timer) { $timer.Dispose() }
    $tray.Dispose()
    $menu.Dispose()
    foreach ($process in @($ui, $broker)) {
        if ($process) {
            try {
                if (-not $process.HasExited) {
                    $process.Kill($true)
                    $process.WaitForExit()
                }
            } catch { Write-Warning 'Unable to stop a tray child process.' }
            finally { $process.Dispose() }
        }
    }
}
