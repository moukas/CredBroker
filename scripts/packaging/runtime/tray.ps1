param([Parameter(Mandatory)][string]$Root, [switch]$Check, [switch]$FromSource, [Threading.Mutex]$StartupMutex)
$ErrorActionPreference = 'Stop'
$desktop = $PSVersionTable.PSEdition -eq 'Desktop'
if (!$desktop -and !$IsWindows) { throw 'Windows only' }
$Root = (Resolve-Path -LiteralPath $Root).Path
$dir = $Root
$registry = Join-Path $Root 'config/resources.json'
if ($FromSource) {
    if (!$env:CB_RESOURCE_CONFIG) {
        $dataDir = if ($env:CB_HOME) { $env:CB_HOME } else { Join-Path $env:LOCALAPPDATA 'CredentialBroker' }
        $registry = Join-Path $dataDir 'config/resources.json'
        if (!(Test-Path -LiteralPath $registry)) {
            [IO.Directory]::CreateDirectory((Split-Path $registry)) | Out-Null
            [IO.File]::Copy((Join-Path $Root 'config/resources.json'), $registry, $false)
        }
    }
} else {
    $version = (Get-Content -LiteralPath (Join-Path $Root 'current') -Raw).Trim()
    if ($version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+[a-zA-Z0-9.-]*$') { throw 'Invalid version' }
    $dir = Join-Path $Root "versions/$version"
}
function Get-TrayExecutable([string]$Component) {
    if ($FromSource) { return Join-Path $Root "src/CredentialBroker.$Component/bin/Release/net10.0/CredentialBroker.$Component.exe" }
    return Join-Path $dir "$Component/CredentialBroker.$Component.exe"
}
$token = $env:CB_ADMIN_TOKEN
if ([string]::IsNullOrWhiteSpace($token)) {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes); $token = [Convert]::ToBase64String($bytes) }
    finally { $rng.Dispose(); [Array]::Clear($bytes, 0, $bytes.Length) }
} elseif ($token.Length -lt 32) { throw 'CB_ADMIN_TOKEN must contain at least 32 characters.' }
function Start-TrayChild([string]$Executable) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.WorkingDirectory = $dir
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.EnvironmentVariables.Remove('CB_ADMIN_TOKEN')
    $start.EnvironmentVariables['CB_ADMIN_STDIN'] = '1'
    $start.RedirectStandardInput = $true
    $start.EnvironmentVariables['CB_QUEUE_SIGNAL'] = $signalId
    if ([string]::IsNullOrWhiteSpace($env:CB_RESOURCE_CONFIG)) {
        $start.EnvironmentVariables['CB_RESOURCE_CONFIG'] = $registry
    }
    if ($Executable -eq (Get-TrayExecutable 'ApprovalUi')) {
        $start.Arguments = '--tray'
        $start.RedirectStandardOutput = $true
        $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    }
    $child = [Diagnostics.Process]::Start($start)
    $child.StandardInput.WriteLine($token)
    return $child
}
function Invoke-ClientPairing([string]$ClientId, [string]$Conversation) {
    if ($ClientId -cnotmatch '^[A-Za-z0-9._-]{1,80}$' -or ($Conversation -and $Conversation -cnotmatch '^[A-Za-z0-9._-]{1,80}$')) {
        throw 'ID musí mít 1 až 80 znaků. Použijte písmena bez diakritiky, číslice, tečku, podtržítko nebo pomlčku.'
    }
    $start = [Diagnostics.ProcessStartInfo]::new((Get-TrayExecutable 'Cli'))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.EnvironmentVariables.Remove('CB_ADMIN_TOKEN')
    $start.EnvironmentVariables['CB_ADMIN_STDIN'] = '1'
    $start.RedirectStandardInput = $true
    # Both IDs are restricted above to single, unquoted ASCII arguments.
    $start.Arguments = if ($Conversation) { "client bind $ClientId $Conversation" } else { "client pair $ClientId" }
    $cli = [Diagnostics.Process]::Start($start)
    $cli.StandardInput.WriteLine($token)
    $cli.StandardInput.Close()
    try {
        $json = $cli.StandardOutput.ReadToEndAsync()
        $errorText = $cli.StandardError.ReadToEndAsync()
        if (!$cli.WaitForExit(105000)) { $cli.Kill(); throw 'Broker neodpověděl včas.' }
        if ($cli.ExitCode -ne 0) {
            if ($errorText.Result -match 'identity_(busy|denied|unavailable)') { throw 'Ověření identity nebylo dokončeno. Zkontrolujte Windows Hello.' }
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
if (!('CredentialBroker.TrayNativeMethods' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace CredentialBroker {
    public static class TrayNativeMethods {
        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DestroyIcon(IntPtr handle);
        public static void ReleaseIcon(IntPtr handle) { DestroyIcon(handle); }
    }
}
'@
}

function New-BrokerTrayIcon([int]$Count) {
    # Render at 32 px so Windows can scale the icon for different taskbar DPIs.
    $bitmap = [Drawing.Bitmap]::new(32, 32, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = $null
    $path = $null
    $fill = $null
    $outline = $null
    $key = $null
    $badge = $null
    $badgeBorder = $null
    $font = $null
    $format = $null
    $handle = [IntPtr]::Zero
    $wrapper = $null
    try {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
        $graphics.Clear([Drawing.Color]::Transparent)
        $path = [Drawing.Drawing2D.GraphicsPath]::new()
        $path.AddBezier(15, 2, 19, 5, 23, 6, 27, 7)
        $path.AddBezier(27, 7, 27, 19, 24, 25, 15, 30)
        $path.AddBezier(15, 30, 6, 25, 3, 19, 3, 7)
        $path.AddBezier(3, 7, 7, 6, 11, 5, 15, 2)
        $path.CloseFigure()
        $fill = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(20, 105, 117))
        $outline = [Drawing.Pen]::new([Drawing.Color]::FromArgb(232, 249, 249), 1.4)
        $graphics.FillPath($fill, $path)
        $graphics.DrawPath($outline, $path)
        $key = [Drawing.SolidBrush]::new([Drawing.Color]::White)
        $graphics.FillEllipse($key, 11, 10, 8, 8)
        $graphics.FillPolygon($key, [Drawing.Point[]]@(
            [Drawing.Point]::new(13, 16), [Drawing.Point]::new(17, 16),
            [Drawing.Point]::new(18, 22), [Drawing.Point]::new(12, 22)))
        if ($Count -gt 0) {
            $badge = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(190, 51, 45))
            $badgeBorder = [Drawing.Pen]::new([Drawing.Color]::White, 1)
            $graphics.FillEllipse($badge, 17, 0, 15, 15)
            $graphics.DrawEllipse($badgeBorder, 17.5, 0.5, 14, 14)
            $label = if ($Count -gt 9) { '9+' } else { [string]$Count }
            $font = [Drawing.Font]::new('Segoe UI', 8, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
            $format = [Drawing.StringFormat]::new()
            $format.Alignment = [Drawing.StringAlignment]::Center
            $format.LineAlignment = [Drawing.StringAlignment]::Center
            $graphics.DrawString($label, $font, $key, [Drawing.RectangleF]::new(17, 0, 15, 15), $format)
        }
        $handle = $bitmap.GetHicon()
        $wrapper = [Drawing.Icon]::FromHandle($handle)
        # Clone before releasing the native handle. The caller owns the clone.
        return [Drawing.Icon]$wrapper.Clone()
    } finally {
        if ($wrapper) { $wrapper.Dispose() }
        if ($handle -ne [IntPtr]::Zero) { [CredentialBroker.TrayNativeMethods]::ReleaseIcon($handle) }
        foreach ($item in @($format, $font, $badgeBorder, $badge, $key, $outline, $fill, $path, $graphics, $bitmap)) {
            if ($item) { $item.Dispose() }
        }
    }
}

function Format-TrayField([string]$Value, [int]$Limit) {
    # Metadata is untrusted. Keep balloon text on one line per field.
    $clean = ($Value -replace '[\x00-\x1f\x7f]', ' ').Trim()
    if (!$clean) { return '—' }
    if ($clean.Length -gt $Limit) { return $clean.Substring(0, $Limit - 1) + '…' }
    return $clean
}

function Get-TrayNotificationText($Request) {
    $client = ([string]$Request.principalId -split '\|client:' )[-1] -split '\|scope:' | Select-Object -First 1
    $profile = if ($Request.profileId) { [string]$Request.profileId } else { [string]$Request.resourceId }
    # Do not include the agent's reason, credential fields, or other free-form request data.
    return "Klient: $(Format-TrayField $client 36)`nProstředí: $(Format-TrayField $Request.environment 20)`nProfil: $(Format-TrayField $profile 48)`nPlatnost: $($Request.requestedTtlSeconds) s"
}

function Get-TrayRequestUrl([string]$RequestId) {
    if ($RequestId -eq '#vault') { return '#vault' }
    if ($RequestId -notmatch '^[A-Za-z0-9_-]+$') { return '' }
    return '#requests/' + $RequestId
}

function Show-BrokerWindow([string]$RequestId) {
    if ($ui -and !$ui.HasExited) {
        $ui.StandardInput.WriteLine(('open ' + (Get-TrayRequestUrl $RequestId)).Trim())
    }
}

function Read-BrokerStatus([string]$Kind) {
    $ui.StandardInput.WriteLine($Kind)
    $line = $ui.StandardOutput.ReadLineAsync()
    if (!$line.Wait(4500) -or !$line.Result -or $line.Result -eq 'null') { throw 'Desktop connection unavailable.' }
    return ($line.Result | ConvertFrom-Json)
}

function Test-TrayPresentation {
    $plain = $null
    $counted = $null
    $plainBitmap = $null
    $countedBitmap = $null
    try {
        $plain = New-BrokerTrayIcon 0
        $counted = New-BrokerTrayIcon 2
        $plainBitmap = $plain.ToBitmap()
        $countedBitmap = $counted.ToBitmap()
        if ($plainBitmap.Width -ne 32 -or $countedBitmap.Width -ne 32 -or
            $plainBitmap.GetPixel(24, 4).ToArgb() -eq $countedBitmap.GetPixel(24, 4).ToArgb()) {
            throw 'Tray icon or badge check failed.'
        }
        $sample = [pscustomobject]@{ principalId = 'local|client:tester|scope:x'; environment = 'Prod'; profileId = 'ProdAdmin'; requestedTtlSeconds = 120; reason = 'must-not-appear' }
        $message = Get-TrayNotificationText $sample
        if ($message -notmatch 'tester' -or $message -notmatch 'ProdAdmin' -or $message -notmatch '120' -or
            $message -match 'must-not-appear' -or (Get-TrayRequestUrl 'req_test') -ne '#requests/req_test') {
            throw 'Tray notification or request link check failed.'
        }
    } finally {
        foreach ($item in @($countedBitmap, $plainBitmap, $counted, $plain)) { if ($item) { $item.Dispose() } }
    }
}

$broker = $null
$ui = $null
$timer = $null
$stopEvents = @()
$trayIcon = $null
$tray = New-Object System.Windows.Forms.NotifyIcon
$trayIcon = New-BrokerTrayIcon 0
$tray.Icon = $trayIcon
$tray.Text = 'Credential Broker'
$menu = New-Object System.Windows.Forms.ContextMenuStrip
$null = $menu.Items.Add('Otevřít správu', $null, { Show-BrokerWindow })
$null = $menu.Items.Add('Spárovat klienta nebo konverzaci', $null, { Show-PairingDialog })
$null = $menu.Items.Add('Ukončit', $null, { [System.Windows.Forms.Application]::Exit() })
$tray.ContextMenuStrip = $menu
$tray.Add_DoubleClick({ Show-BrokerWindow })
try {
    $signalId = [guid]::NewGuid().ToString('N')
    $queueSignal = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::AutoReset, "CredBroker-$signalId")
    $broker = Start-TrayChild (Get-TrayExecutable 'BrokerHost')
    $ui = Start-TrayChild (Get-TrayExecutable 'ApprovalUi')
    if ($FromSource -and !$Check) {
        foreach ($child in @($ui, $broker)) {
            $stopEvents += [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::AutoReset, "CredBroker-TrayStop-$($child.Id)")
        }
    }
    if ($ui) {
        $ready = $false
        for ($i=0; $i -lt 50; $i++) {
            if ($broker.HasExited -or $ui.HasExited) { throw 'Broker or UI stopped during startup.' }
            try {
                $page = Read-BrokerStatus 'status'
                if ($page.status -eq 'ok') { $ready = $true; break }
            } catch { Start-Sleep -Milliseconds 200 }
        }
        if (!$ready) { throw 'Tray health check failed.' }
        if ($Check) {
            Test-TrayPresentation
            Write-Host 'PASS tray startup, private admin token and dashboard'
            Write-Host 'PASS tray icon, queue badge, notification metadata and request link'
            return
        }
        Write-Host 'Credential Broker: desktop (WebView2)'
        Write-Host 'Pro ukončení použijte ikonu Credential Broker v oznamovací oblasti.'
        Show-BrokerWindow
    }
    $tray.Visible = $true
    $timer = New-Object System.Windows.Forms.Timer
    $timer.Interval = 300
    $script:pendingIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $script:notificationQueue = [Collections.Generic.Queue[object]]::new()
    $script:expirySeen = @{}
    $script:nextExpiry = [DateTime]::MinValue
    $script:nextPoll = [DateTime]::MinValue
    $script:nextBalloon = [DateTime]::MinValue
    $script:lastBalloonRequestId = $null
    $script:trayCount = 0
    $timer.Add_Tick({
        foreach ($eventHandle in $stopEvents) {
            if ($eventHandle.WaitOne(0)) {
                [System.Windows.Forms.Application]::Exit()
                return
            }
        }
        if ($broker.HasExited -or $ui.HasExited) {
            $script:lastBalloonRequestId = $null
            $tray.ShowBalloonTip(5000, 'Credential Broker', 'Broker nebo správa byla ukončena. Zkontrolujte konfiguraci.', [System.Windows.Forms.ToolTipIcon]::Error)
            [System.Windows.Forms.Application]::Exit()
            return
        }
        $now = [DateTime]::UtcNow
        if ($queueSignal.WaitOne(0) -or $now -ge $script:nextPoll) {
            $script:nextPoll = $now.AddSeconds(5)
            try {
                $pending = Read-BrokerStatus 'pending'
                $currentIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                foreach ($request in $pending) {
                    if (!$request.requestId -or !$currentIds.Add([string]$request.requestId)) { continue }
                    if (!$script:pendingIds.Contains([string]$request.requestId)) {
                        $script:notificationQueue.Enqueue([pscustomobject]@{
                            Id = [string]$request.requestId
                            Text = Get-TrayNotificationText $request
                            Important = ($request.environment -in @('Prod','ProdAdmin'))
                        })
                    }
                }
                $script:pendingIds = $currentIds
                $count = $currentIds.Count
                if ($count -ne $script:trayCount) {
                    $newIcon = New-BrokerTrayIcon $count
                    $oldIcon = $script:trayIcon
                    $tray.Icon = $newIcon
                    $script:trayIcon = $newIcon
                    $oldIcon.Dispose()
                    $script:trayCount = $count
                }
                $tray.Text = "Credential Broker · Čekající žádosti: $count"
            } catch {
                # Preserve the last successful snapshot so transient failures do not repeat alerts.
                $tray.Text = 'Credential Broker · Správa nedostupná'
            }
        }
        # Only mark warnings as seen when Windows has been asked to display them.
        if ($now -ge $script:nextExpiry -and $now -ge $script:nextBalloon) {
            $script:nextExpiry = $now.AddSeconds(15)
            try {
                $notices = Read-BrokerStatus 'expiry'
                $current = @{}
                $fresh = @()
                foreach ($entry in $notices) {
                    if (!$entry.key) { continue }
                    $current[$entry.key] = $true
                    if (!$script:expirySeen.ContainsKey($entry.key)) { $fresh += $entry }
                }
                if ($fresh.Count) {
                    $first = $fresh[0]
                    $title = if ($first.stage -eq 'expired') { 'Platnost údaje skončila' } elseif ($first.stage -eq 'critical') { 'Platnost údaje brzy skončí' } else { 'Blíží se konec platnosti' }
                    $text = "$(Format-TrayField $first.label 95) · $($first.expires)"
                    if ($fresh.Count -gt 1) { $text += " (+$($fresh.Count - 1) dalších)" }
                    $script:lastBalloonRequestId = '#vault'
                    $tray.ShowBalloonTip(8000, "CredBroker · $title", $text, [Windows.Forms.ToolTipIcon]::Warning)
                    $script:nextBalloon = $now.AddSeconds(10)
                }
                $script:expirySeen = $current
            } catch { } # Retry on the next poll without discarding earlier warnings.
        }
        # Windows displays one balloon at a time. Drop requests already handled while queued.
        if ($now -ge $script:nextBalloon) {
            while ($script:notificationQueue.Count -gt 0) {
                $notice = $script:notificationQueue.Dequeue()
                if (!$script:pendingIds.Contains($notice.Id)) { continue }
                $script:lastBalloonRequestId = $notice.Id
                $burst = $script:pendingIds.Count -ge 5
                $title = if ($burst) { "Credential Broker · Čeká $($script:pendingIds.Count) žádostí" } else { 'Credential Broker · Nová žádost' }
                $kind = if ($burst -or $notice.Important) { [Windows.Forms.ToolTipIcon]::Warning } else { [Windows.Forms.ToolTipIcon]::Info }
                $tray.ShowBalloonTip(8000, $title, $notice.Text, $kind)
                $script:nextBalloon = $now.AddSeconds(10)
                break
            }
        }
    })
    $tray.Add_BalloonTipClicked({ Show-BrokerWindow $script:lastBalloonRequestId })
    $timer.Start()
    if ($StartupMutex) { $StartupMutex.ReleaseMutex() }
    [System.Windows.Forms.Application]::Run()
} finally {
    $token = $null
    if ($timer) { $timer.Stop(); $timer.Dispose() }
    if ($queueSignal) { $queueSignal.Dispose() }
    foreach ($eventHandle in $stopEvents) { $eventHandle.Dispose() }
    $tray.Visible = $false
    $tray.Dispose()
    if ($trayIcon) { $trayIcon.Dispose() }
    $menu.Dispose()
    if ($ui -and !$ui.HasExited) {
        try { $ui.StandardInput.WriteLine('quit'); $null = $ui.WaitForExit(2500) } catch { }
    }
    if ($broker -and !$broker.HasExited) {
        try { $broker.StandardInput.Close(); $null = $broker.WaitForExit(3500) } catch { }
    }
    foreach ($process in @($ui, $broker)) {
        if ($process) {
            try {
                if (-not $process.HasExited) {
                    if ($desktop) {
                        & "$env:SystemRoot\System32\taskkill.exe" /PID $process.Id /T /F | Out-Null
                        if (!$process.HasExited -and $LASTEXITCODE) { $process.Kill() }
                    } else { $process.Kill($true) }
                    $process.WaitForExit()
                }
            } catch { Write-Warning 'Unable to stop a tray child process.' }
            finally { $process.Dispose() }
        }
    }
}
