param(
    [Parameter(Mandatory)][ValidateSet('Install','Rollback','Uninstall')][string]$Action,
    [Parameter(Mandatory)][string]$Root,
    [string]$Package,
    [string]$Version,
    [switch]$Startup,
    [switch]$ConfirmRemoval
)
$ErrorActionPreference = 'Stop'
$Root = [IO.Path]::GetFullPath($Root)
if ($Root -eq [IO.Path]::GetPathRoot($Root) -or $Root -eq $HOME) { throw 'Choose a dedicated installation directory.' }
$marker = Join-Path $Root '.credential-broker-install'
$current = Join-Path $Root 'current'
$previous = Join-Path $Root 'previous'
$startupRecord = Join-Path $Root '.startup-entry'
$pattern = '^[0-9]+\.[0-9]+\.[0-9]+[a-zA-Z0-9.-]*$'
$startupPath = if ($IsWindows) {
    Join-Path ([Environment]::GetFolderPath('Startup')) 'CredentialBroker.lnk'
} elseif ($IsMacOS) {
    Join-Path $HOME 'Library/LaunchAgents/local.credentialbroker.plist'
} else {
    Join-Path ($env:XDG_CONFIG_HOME ?? (Join-Path $HOME '.config')) 'systemd/user/credential-broker.service'
}
function Set-CurrentVersion([string]$Value) {
    if ($Value -notmatch $pattern -or -not (Test-Path -LiteralPath (Join-Path $Root "versions/$Value/package-version.txt"))) { throw 'Invalid or missing version.' }
    if ((Test-Path -LiteralPath $current) -and (Get-Content -LiteralPath $current -Raw).Trim() -eq $Value) { return }
    if (Test-Path -LiteralPath $current) {
        $old = (Get-Content -LiteralPath $current -Raw).Trim()
        Set-Content -LiteralPath $previous -Value $old -NoNewline -Encoding utf8NoBOM
    }
    $temp = Join-Path $Root 'current.new'
    Set-Content -LiteralPath $temp -Value $Value -NoNewline -Encoding utf8NoBOM
    [IO.File]::Move($temp, $current, $true)
}
function Invoke-StartupChange([bool]$Enable) {
    if ($Enable) {
        if (Test-Path -LiteralPath $startupPath) { throw "Startup entry already exists: $startupPath" }
        New-Item -ItemType Directory -Force -Path (Split-Path $startupPath) | Out-Null
        if ($IsWindows) {
            $shell = New-Object -ComObject WScript.Shell
            $link = $shell.CreateShortcut($startupPath)
            $link.TargetPath = (Get-Command pwsh).Source
            $link.Arguments = '-NoProfile -WindowStyle Hidden -File "' + (Join-Path $Root 'tray.ps1') + '" -Root "' + $Root + '"'
            $link.WorkingDirectory = $Root
            $link.Save()
        } elseif ($IsMacOS) {
            $escaped = [Security.SecurityElement]::Escape((Join-Path $Root 'broker.sh'))
            $plist = '<?xml version="1.0" encoding="UTF-8"?><!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd"><plist version="1.0"><dict><key>Label</key><string>local.credentialbroker</string><key>ProgramArguments</key><array><string>/bin/sh</string><string>' + $escaped + '</string></array><key>RunAtLoad</key><true/></dict></plist>'
            Set-Content -LiteralPath $startupPath -Value $plist -Encoding utf8NoBOM
        } else {
            if ($Root -match '[\r\n%"]') { throw 'Unsupported systemd path characters.' }
            $unit = "[Unit]`nDescription=Credential Broker`n`n[Service]`nExecStart=/bin/sh `"$Root/broker.sh`"`nRestart=on-failure`n`n[Install]`nWantedBy=default.target`n"
            Set-Content -LiteralPath $startupPath -Value $unit -NoNewline -Encoding utf8NoBOM
            & systemctl --user daemon-reload
            if ($LASTEXITCODE -ne 0) { throw 'systemctl daemon-reload failed.' }
            & systemctl --user enable credential-broker.service
            if ($LASTEXITCODE -ne 0) { throw 'systemctl enable failed.' }
        }
        Set-Content -LiteralPath $startupRecord -Value $startupPath -Encoding utf8NoBOM
    } elseif ((Test-Path -LiteralPath $startupRecord) -and (Test-Path -LiteralPath $startupPath)) {
        if ((Get-Content -LiteralPath $startupRecord -Raw).Trim() -ne $startupPath) { throw 'Startup record mismatch.' }
        if (-not $IsWindows -and -not $IsMacOS) {
            & systemctl --user disable --now credential-broker.service
            if ($LASTEXITCODE -ne 0) { throw 'systemctl disable failed.' }
        } elseif ($IsMacOS) {
            $uid = (& id -u).Trim()
            & launchctl bootout "gui/$uid" $startupPath 2>$null
        }
        Remove-Item -LiteralPath $startupPath
        Remove-Item -LiteralPath $startupRecord
        if (-not $IsWindows -and -not $IsMacOS) { & systemctl --user daemon-reload }
    }
}
switch ($Action) {
    Install {
        if (-not $Package) { throw 'Supply -Package pointing to a published version directory.' }
        $Package = (Resolve-Path -LiteralPath $Package).Path
        $v = (Get-Content -LiteralPath (Join-Path $Package 'package-version.txt') -Raw).Trim()
        if ($v -notmatch $pattern) { throw 'Invalid package version.' }
        $rid = (Get-Content -LiteralPath (Join-Path $Package 'package-runtime.txt') -Raw).Trim()
        $os = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
        $arch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant()
        if ($rid -ne "$os-$arch") { throw "Package runtime $rid does not match $os-$arch." }
        if ((Test-Path -LiteralPath $Root) -and -not (Test-Path -LiteralPath $marker) -and @(Get-ChildItem -LiteralPath $Root -Force).Count) { throw 'Installation directory must be empty or managed by this installer.' }
        New-Item -ItemType Directory -Force -Path $Root | Out-Null
        $target = Join-Path $Root "versions/$v"
        if (Test-Path -LiteralPath $target) { throw 'Version already installed.' }
        foreach ($component in @('BrokerHost','ApprovalUi','Cli','Mcp')) {
            $suffix = if ($IsWindows) { '.exe' } else { '' }
            if (-not (Test-Path -LiteralPath (Join-Path $Package "$component/CredentialBroker.$component$suffix"))) { throw "Missing $component executable." }
        }
        New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
        Copy-Item -LiteralPath $Package -Destination $target -Recurse
        # Keep editable registry data outside versioned binaries across updates and rollbacks.
        $registry = Join-Path $Root 'config/resources.json'
        if (-not (Test-Path -LiteralPath $registry)) {
            $source = Join-Path $target 'BrokerHost/config/resources.json'
            if (Test-Path -LiteralPath $current) {
                $active = (Get-Content -LiteralPath $current -Raw).Trim()
                if ($active -notmatch $pattern) { throw 'Invalid active version.' }
                $oldRegistry = Join-Path $Root "versions/$active/BrokerHost/config/resources.json"
                if (Test-Path -LiteralPath $oldRegistry) { $source = $oldRegistry }
            }
            if (-not (Test-Path -LiteralPath $source)) { throw 'Package registry is missing.' }
            New-Item -ItemType Directory -Force -Path (Split-Path $registry) | Out-Null
            Copy-Item -LiteralPath $source -Destination $registry
        }
        Set-Content -LiteralPath $marker -Value 'CredentialBroker per-user installation' -Encoding utf8NoBOM
        foreach ($file in @('broker.sh','tray.ps1')) {
            $content = (Get-Content -LiteralPath (Join-Path $target "runtime/$file") -Raw).Replace("`r`n","`n")
            # Windows PowerShell 5.1 needs a BOM to read the Czech tray labels correctly.
            $encoding = if ($file -eq 'tray.ps1') { [Text.UTF8Encoding]::new($true) } else { [Text.UTF8Encoding]::new($false) }
            [IO.File]::WriteAllText((Join-Path $Root $file), $content, $encoding)
        }
        if (-not $IsWindows) {
            & chmod -R u+X (Join-Path $target 'BrokerHost') (Join-Path $target 'ApprovalUi') (Join-Path $target 'Cli') (Join-Path $target 'Mcp')
            foreach ($component in @('BrokerHost','ApprovalUi','Cli','Mcp')) {
                & chmod u+x (Join-Path $target "$component/CredentialBroker.$component")
            }
            $shim = Join-Path $target 'BrokerHost/shim/CredentialBroker.ProcessShim'
            if (Test-Path -LiteralPath $shim) { & chmod u+x $shim }
        }
        Set-CurrentVersion $v
        if ($Startup -and -not (Test-Path -LiteralPath $startupRecord)) { Invoke-StartupChange $true }
    }
    Rollback {
        if (-not (Test-Path -LiteralPath $marker)) { throw 'Not a managed installation.' }
        $v = if ($Version) { $Version } else { (Get-Content -LiteralPath $previous -Raw).Trim() }
        Set-CurrentVersion $v
    }
    Uninstall {
        if (-not $ConfirmRemoval) { throw 'Use -ConfirmRemoval to remove installed binaries.' }
        if (-not (Test-Path -LiteralPath $marker)) { throw 'Not a managed installation.' }
        Invoke-StartupChange $false
        foreach ($name in @('versions','current','previous','current.new','broker.sh','tray.ps1','.startup-entry')) {
            $path = Join-Path $Root $name
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
        }
    }
}
