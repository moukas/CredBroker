# Run after dotnet build -c Release. Requires an unused broker endpoint.
[CmdletBinding()]
param([string]$Configuration = 'Release', [string]$Package, [switch]$Browser,
    [ValidateSet('passphrase','dpapi','secret-service')][string]$Protector = 'passphrase')
$ErrorActionPreference = 'Stop'
if ($Protector -eq 'secret-service' -and (!$IsLinux -or $env:CB_ISOLATED_KEYRING -ne 'yes')) {
    throw 'Use tests/linux-secret-service.sh with a disposable keyring.'
}
if ($Protector -eq 'dpapi' -and !$IsWindows) { throw 'DPAPI requires Windows.' }
$root = Split-Path $PSScriptRoot -Parent
$tempBase = if ($IsWindows) { [IO.Path]::GetTempPath() } else { '/tmp' }
$homeDir = Join-Path $tempBase ('cb-e2e-' + [guid]::NewGuid().ToString('N'))
$children = [Collections.Generic.List[Diagnostics.Process]]::new()
$adminToken = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))

function Assert-E2E([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}
function New-E2EStartInfo([string]$Project) {
    if ($Package) {
        $suffix = if ($IsWindows) { '.exe' } else { '' }
        $component = $Project.Split('.')[-1]
        $path = Join-Path $Package "$component/$Project$suffix"
        return [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $path).Path)
    }
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.ArgumentList.Add((Join-Path $root "src/$Project/bin/$Configuration/net10.0/$Project.dll"))
    return $info
}
function Start-E2EProcess([string]$Project, [string]$ClientToken = '', [string]$Mode = '--test-http', [string]$ClientId = 'e2e-agent') {
    $start = New-E2EStartInfo $Project
    if ($Mode -in '--codex-threads','--claude-hook') { $start.ArgumentList.Add($Mode) }
    if ($Mode -eq '--claude-hook') {
        $start.ArgumentList.Add($ClientId)
        $start.ArgumentList.Add((Join-Path $homeDir 'claude.token'))
    }
    if ($Mode.StartsWith('--host ')) {
        $start.ArgumentList.Add('--host')
        $start.ArgumentList.Add($Mode.Substring(7))
    }
    $null = $start.Environment.Remove('CB_CLIENT_TOKEN_FILE')
    if ($Project -eq 'CredentialBroker.ApprovalUi') {
        $start.ArgumentList.Add($Mode)
        $start.Environment['CB_TEST_HTTP'] = '1'
    }
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['CB_HOME'] = $homeDir
    $start.Environment['CB_RUNTIME_DIR'] = $homeDir
    $start.Environment['CB_RESOURCE_CONFIG'] = Join-Path $homeDir 'resources.json'
    if ($Project -in @('CredentialBroker.BrokerHost', 'CredentialBroker.ApprovalUi')) {
        $start.Environment['CB_ADMIN_TOKEN'] = $adminToken
    } else {
        $start.Environment.Remove('CB_ADMIN_TOKEN') | Out-Null
    }
    if ($Project -eq 'CredentialBroker.BrokerHost') {
        $start.Environment.Remove('CB_ADMIN_TOKEN') | Out-Null
        $start.Environment['CB_ADMIN_STDIN'] = '1'
        $start.Environment.Remove('CB_HA_WEBHOOK_URL') | Out-Null
        if ($IsWindows) { $start.Environment['CB_QUEUE_SIGNAL'] = $env:CB_PIPE_INSTANCE }
        $start.Environment['CB_KEY_PROTECTOR'] = $Protector
        $start.Environment.Remove('CB_VAULT_PASSPHRASE') | Out-Null
        if ($Protector -eq 'passphrase') { $start.Environment['CB_VAULT_PASSPHRASE'] = $adminToken }
        $start.Environment['CB_ENV_FILE'] = Join-Path $homeDir '.env'
        $start.Environment['CB_ENV_CLIENT'] = 'e2e-agent'
        $start.Environment['CB_EDIT_REGISTRY'] = '1'
    } else {
        $start.Environment.Remove('CB_VAULT_PASSPHRASE') | Out-Null
    }
    $start.Environment['CB_CLIENT_ID'] = $ClientId
    $start.Environment['CB_CLIENT_TOKEN'] = $ClientToken
    $start.Environment['CB_UI_PORT'] = [string]$uiPort
    $process = [Diagnostics.Process]::Start($start)
    if ($Project -eq 'CredentialBroker.BrokerHost') { $process.StandardInput.WriteLine($adminToken) }
    # Drain stderr so a long-running host cannot block on a full pipe.
    if ($Mode -eq '--test-http') { $null = $process.StandardError.ReadToEndAsync() }
    $children.Add($process)
    return $process
}
function Invoke-E2ECli([string[]]$Arguments, [string]$PairedToken = '') {
    $start = New-E2EStartInfo 'CredentialBroker.Cli'
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    $start.Environment['CB_HOME'] = $homeDir
    $start.Environment['CB_RUNTIME_DIR'] = $homeDir
    $start.Environment['CB_ADMIN_TOKEN'] = $adminToken
    if ($PairedToken) {
        $start.Environment.Remove('CB_ADMIN_TOKEN') | Out-Null
        $start.Environment['CB_CLIENT_ID'] = 'e2e-agent'
        $start.Environment['CB_CLIENT_TOKEN'] = $PairedToken
    }
    $cli = [Diagnostics.Process]::Start($start)
    $outTask = $cli.StandardOutput.ReadToEndAsync()
    $errTask = $cli.StandardError.ReadToEndAsync()
    if (!$cli.WaitForExit(15000)) { $cli.Kill(); throw 'CLI timed out.' }
    if ($cli.ExitCode -ne 0) { throw "CLI failed: $($errTask.Result)" }
    if ($PairedToken) { return $outTask.Result }
    return ($outTask.Result | ConvertFrom-Json)
}
function Invoke-E2EMcp($Process, [string]$Tool, $Arguments = @{}) {
    $request = @{ jsonrpc = '2.0'; id = 1; method = 'tools/call'; params = @{ name = $Tool; arguments = $Arguments } } | ConvertTo-Json -Depth 20 -Compress
    $Process.StandardInput.WriteLine($request)
    $Process.StandardInput.Flush()
    $read = $Process.StandardOutput.ReadLineAsync()
    if (!$read.Wait(15000)) { throw "MCP $Tool timed out." }
    $response = $read.Result | ConvertFrom-Json
    if ($script:fakeSecret) { Assert-E2ENoSecret $read.Result $script:fakeSecret "MCP $Tool response" }
    if ($response.error) {
        $exception = [Exception]::new("MCP $Tool failed: $($response.error.message)")
        $exception.Data['McpCode'] = $response.error.code
        $exception.Data['BrokerCode'] = ($response.error.message -split ':', 2)[0]
        throw $exception
    }
    return ($response.result.content[0].text | ConvertFrom-Json)
}
function Assert-E2EMcpDenied($Process, [string]$Tool, $Arguments, [string]$Code) {
    try { $null = Invoke-E2EMcp $Process $Tool $Arguments }
    catch {
        Assert-E2E ($_.Exception.Data['McpCode'] -eq -32010 -and $_.Exception.Data['BrokerCode'] -eq $Code) "Unexpected failure for $Tool. Expected $Code. $($_.Exception.Message)"
        return
    }
    throw "$Tool unexpectedly succeeded."
}
function Assert-E2EPost([string]$Path, $Body, [int]$Status, [hashtable]$Headers) {
    $result = Invoke-WebRequest "$uiUrl$Path" -Method Post -Headers $Headers -Body $Body -SkipHttpErrorCheck -MaximumRedirection 0
    Assert-E2E ([int]$result.StatusCode -eq $Status) "Unexpected HTTP status $($result.StatusCode) for $Path. Expected $Status."
}
function Copy-E2EBody([hashtable]$Body, [hashtable]$Changes) {
    $copy = $Body.Clone()
    foreach ($key in $Changes.Keys) { $copy[$key] = $Changes[$key] }
    return $copy
}
function Assert-E2ENoSecret([string]$Text, [string]$Secret, [string]$Surface) {
    Assert-E2E (!$Text.Contains($Secret)) "Synthetic secret appeared in $Surface."
}
function Invoke-E2EBrowser([string]$Action, [string]$Id) {
    $scriptPath = Join-Path $PSScriptRoot 'browser.py'
    if ($IsWindows) { & py -3 $scriptPath $uiUrl $Action $Id }
    else { & python3 $scriptPath $uiUrl $Action $Id }
    if ($LASTEXITCODE -ne 0) { throw "Browser check failed during $Action." }
}

try {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $uiPort = $listener.LocalEndpoint.Port
    $listener.Stop()
    $uiUrl = "http://127.0.0.1:$uiPort"
    $previousPipe = $env:CB_PIPE_INSTANCE
    if ($IsWindows) {
        $env:CB_PIPE_INSTANCE = [guid]::NewGuid().ToString('N')
        $queueSignal = [Threading.EventWaitHandle]::new($false, [Threading.EventResetMode]::AutoReset, "CredBroker-$env:CB_PIPE_INSTANCE")
    }
    $null = New-Item -ItemType Directory -Path $homeDir
    # Explicit opt-in for the manual production consent scenario in this disposable home.
    @{
        revision = 'e2e'; verifyOpen = $false; verifyEdits = $false; verifyPairing = $false
        idleMinutes = 15; allowProdConversation = $true; localTest = 'Auto'; dev = 'Auto'
        sandbox = 'Auto'; staging = 'Manual'; prod = 'Manual'; prodAdmin = 'Identity'
    } | ConvertTo-Json | Set-Content (Join-Path $homeDir 'security.json') -Encoding utf8
    $launch = if ($IsWindows) {
        @{ windows = @{ executable = 'powershell.exe'; fixedArguments = @('-NoProfile','-NonInteractive','-Command','if ($env:DEMO_TOKEN) { Write-Output synthetic } else { exit 2 }') } }
    } elseif ($IsMacOS) {
        @{ macos = @{ executable = '/bin/sh'; fixedArguments = @('-c','test -n "$DEMO_TOKEN" && echo synthetic') } }
    } else {
        @{ linux = @{ executable = '/bin/sh'; fixedArguments = @('-c','test -n "$DEMO_TOKEN" && echo synthetic') } }
    }
    $profiles = @(
        foreach ($entry in @(
            @{ id = 'sandbox/read'; environment = 'Sandbox'; operation = 'read' },
            @{ id = 'prod/read'; environment = 'Prod'; operation = 'read' },
            @{ id = 'prod/write'; environment = 'Prod'; operation = 'write' }
        )) {
            @{
                id = $entry.id; displayName = $entry.id; serverId = 'demo'; endpoint = 'https://example.invalid'
                aliases = @('issues') + @(if ($entry.id -eq 'sandbox/read') { 'Team tracker' }); purpose = "Test $($entry.operation)"
                permissions = @('common', $entry.operation)
                profileId = $entry.id; environment = $entry.environment
                allowedOperations = @('process.run', $entry.operation); allowedDeliveries = @('ProcessEnv')
                approvalMode = 'Manual'; processProfile = @{ platforms = $launch; staticSecretBindings = @{ DEMO_TOKEN = "demo/$($entry.id)/token" } }
            }
        }
    )
    $profiles | ConvertTo-Json -Depth 15 | Set-Content (Join-Path $homeDir 'resources.json') -Encoding utf8
    Set-Content -LiteralPath (Join-Path $homeDir '.env') -Value "APP_PASSWORD='Synthetic!241-test'
PORT=1234" -Encoding utf8
    $broker = Start-E2EProcess 'CredentialBroker.BrokerHost'
    $ready = $false
    for ($i = 0; $i -lt 50; $i++) {
        if ($broker.HasExited) { throw 'Broker exited during startup.' }
        try { $null = Invoke-E2ECli @('health'); $ready = $true; break } catch { Start-Sleep -Milliseconds 200 }
    }
    Assert-E2E $ready 'Broker did not start.'
    $paired = Invoke-E2ECli @('client','pair','e2e-agent')
    & (Join-Path $PSScriptRoot 'codex-metadata.ps1')
    $a = Invoke-E2ECli @('client','bind','e2e-agent','conversation-a')
    $b = Invoke-E2ECli @('client','bind','e2e-agent','conversation-b')
    $mcpA = Start-E2EProcess 'CredentialBroker.Mcp' $a.clientToken
    $mcpB = Start-E2EProcess 'CredentialBroker.Mcp' $b.clientToken
    $probes = @('--pipeline-check')
    if (($Browser -and $IsWindows) -or $env:CB_DESKTOP_CHECK -eq '1') { $probes += '--desktop-check' }
    $languageFile = Join-Path $homeDir 'ui-language.txt'
    [IO.File]::WriteAllText($languageFile, 'en')
    foreach ($probe in $probes) {
        $testUi = Start-E2EProcess 'CredentialBroker.ApprovalUi' '' $probe
        $probeOutput = $testUi.StandardOutput.ReadToEndAsync()
        $probeError = $testUi.StandardError.ReadToEndAsync()
        if (!$testUi.WaitForExit(35000)) { $testUi.Kill($true); throw "Timeout $probe" }
        Assert-E2E ($testUi.ExitCode -eq 0 -and $probeOutput.Result.Contains('PASS')) "Desktop failed $probe $($probeError.Result)"
        Write-Host $probeOutput.Result
    }
    [IO.File]::WriteAllText($languageFile, 'cs')
    $ui = Start-E2EProcess 'CredentialBroker.ApprovalUi'
    $ready = $false
    for ($i = 0; $i -lt 50; $i++) {
        try { $page = Invoke-WebRequest "$uiUrl/" -SessionVariable uiSession; $ready = $true; break }
        catch { Start-Sleep -Milliseconds 200 }
    }
    Assert-E2E $ready 'Approval UI did not start.'
    $help = Invoke-E2EMcp $mcpA 'broker_help'
    Assert-E2E ($help.tools.name -contains 'process_run') 'MCP help omitted process execution.'
    $inventory = @(Invoke-E2EMcp $mcpA 'profiles_list')
    Assert-E2E ($inventory.Count -eq 3) 'Discovery did not return all demo profiles.'
    Assert-E2E ($help.tools.name -contains 'profile_find') 'Missing discovery tool.'
    foreach ($service in @('DEMO', 'ISSUES', 'team TRACKER', 'EXAMPLE.invalid', 'https://example.invalid/')) {
        $ambiguous = Invoke-E2EMcp $mcpA 'profile_find' @{ service = $service }
        Assert-E2E ($ambiguous.status -eq 'ambiguous' -and !$ambiguous.resource_id -and $ambiguous.candidates.Count -eq 3) 'Ambiguous service selected a credential.'
    }
    $ambiguous = Invoke-E2EMcp $mcpA 'profile_find' @{ service = 'issues'; environment = 'Prod' }
    Assert-E2E ($ambiguous.status -eq 'ambiguous' -and !$ambiguous.resource_id) 'Multiple production credentials selected.'
    $resolved = Invoke-E2EMcp $mcpA 'profile_find' @{ service = 'issues'; environment = 'Prod'; permissions = @('common','read'); credential_kind = 'Token' }
    Assert-E2E ($resolved.status -eq 'unique' -and $resolved.resource_id -eq 'prod/read') 'Production read resolution failed.'
    foreach ($filter in @(@{service='issues'; permissions=@('read','write')}, @{service='issues'; environment='Dev'}, @{service='issue'}, @{service='example.invalid.other'}, @{service='issues'; credential_kind='ApiKey'}, @{service='issues'; permissions=@('READ')})) {
        $absent = Invoke-E2EMcp $mcpA 'profile_find' $filter
        Assert-E2E ($absent.status -eq 'not_found' -and !$absent.resource_id) 'Missing profile filter was relaxed.'
    }
    Write-Host 'PASS MCP service, aliases, host, strict filters and ambiguity'
    $saved = @{}
    foreach ($key in @('CB_CLIENT_ID','CB_CLIENT_TOKEN','CB_HOME','CB_RUNTIME_DIR','CB_CLI_PATH')) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
    }
    try {
        $env:CB_CLIENT_ID = 'e2e-agent'
        $env:CB_CLIENT_TOKEN = $a.clientToken
        $env:CB_HOME = $env:CB_RUNTIME_DIR = $homeDir
        $env:CB_CLI_PATH = if ($Package) { (New-E2EStartInfo 'CredentialBroker.Cli').FileName } else {
            Join-Path $root "src/CredentialBroker.Cli/bin/$Configuration/net10.0/CredentialBroker.Cli.dll"
        }
        $module = if ($Package) { Join-Path $Package 'CredBroker/CredBroker.psm1' } else { Join-Path $root 'scripts/CredBroker/CredBroker.psm1' }
        Import-Module $module -Force -Scope Local
        Assert-E2E (@(Get-CBProfile -ServerId demo).Count -eq 3) 'PowerShell discovery failed.'
    } finally {
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    }
    $csrf = [Net.WebUtility]::HtmlDecode([regex]::Match($page.Content, 'name="csrf"\s+value="([^"]+)"').Groups[1].Value)
    if (!$csrf) { $csrf = [Net.WebUtility]::HtmlDecode([regex]::Match($page.Content, "name='csrf'\s+value='([^']+)'").Groups[1].Value) }
    Assert-E2E ([bool]$csrf) 'Dashboard lacked CSRF token.'
    $fakeSecret = [guid]::NewGuid().ToString('N')
    $secretBody = @{ csrf = $csrf; id = 'demo/prod/read/token'; owner = 'demo'; value = $fakeSecret; confirm = 'yes' }
    Assert-E2EPost '/manage/language' @{csrf='bad'; confirm='yes'; language='en'} 403 @{ Origin = $uiUrl }
    Assert-E2EPost '/manage/language' @{csrf=$csrf; confirm='yes'; language='de'} 400 @{ Origin = $uiUrl }
    Assert-E2E ([IO.File]::ReadAllText($languageFile) -eq 'cs') 'Invalid request changed language'
    Assert-E2EPost '/manage/secret' (Copy-E2EBody $secretBody @{ csrf = 'invalid' }) 403 @{ Origin = $uiUrl }
    Assert-E2EPost '/manage/secret' $secretBody 403 @{ Origin = 'http://example.invalid' }
    Assert-E2EPost '/manage/secret' $secretBody 403 @{}
    Assert-E2EPost '/manage/secret' $secretBody 403 @{ Origin = 'null' }
    Assert-E2EPost '/manage/secret' $secretBody 403 @{ Origin = $uiUrl; 'Sec-Fetch-Site' = 'cross-site' }
    Assert-E2EPost '/manage/secret' (Copy-E2EBody $secretBody @{ confirm = 'no' }) 400 @{ Origin = $uiUrl }
    $savedPage = Invoke-WebRequest "$uiUrl/manage/secret" -Method Post -WebSession $uiSession -Headers @{ Origin = $uiUrl } -Body @{
        csrf = $csrf; id = 'demo/prod/read/token'; owner = 'demo'; value = $fakeSecret; confirm = 'yes'
    }
    Assert-E2E (!$savedPage.Content.Contains($fakeSecret)) 'UI returned the imported token.'
    & (Join-Path $PSScriptRoot 'host-metadata.ps1')
    $sessionA = Invoke-E2EMcp $mcpA 'session_open' @{ project = 'demo'; conversation_id = 'conversation-a' }
    $sessionB = Invoke-E2EMcp $mcpB 'session_open' @{ project = 'demo'; conversation_id = 'conversation-b' }
    Assert-E2E ($sessionA.verifiedConversation -and $sessionB.verifiedConversation) 'Sessions were not verified.'
    & (Join-Path $PSScriptRoot 'proposal-e2e.ps1')
    $requestArgs = @{ session_id = $sessionA.sessionId; resource_id = 'prod/read'; operations = @('process.run','read'); requested_ttl_seconds = 300; delivery = 'ProcessEnv'; reusable = $true }
    $request = Invoke-E2EMcp $mcpA 'access_request' $requestArgs
    if ($IsWindows) { Assert-E2E ($queueSignal.WaitOne(3000)) 'Broker did not signal the tray.' }
    Assert-E2E ($request.state -eq 'Pending') 'Production request did not await approval.'
    if ($Browser) {
        # Dispatch a burst of independent requests over parallel MCP transports.
        $agents = @(foreach ($n in 1..5) { Start-E2EProcess 'CredentialBroker.Mcp' $b.clientToken })
        for ($i = 0; $i -lt $agents.Count; $i++) {
            $inputData = $requestArgs.Clone()
            $inputData.session_id = $sessionB.sessionId
            $inputData.reason = "Kontrola oprávnění $i"
            $inputData.resource_id = @("sandbox/read", "prod/write")[$i % 2]
            $inputData.operations = @("process.run")
            $packet = @{ jsonrpc = '2.0'; id = $i; method = 'tools/call'; params = @{ name = 'access_request'; arguments = $inputData } }
            $agents[$i].StandardInput.WriteLine(($packet | ConvertTo-Json -Depth 20 -Compress))
            $agents[$i].StandardInput.Flush()
        }
        foreach ($agent in $agents) {
            $read = $agent.StandardOutput.ReadLineAsync()
            Assert-E2E ($read.Wait(15000)) 'Concurrent MCP timeout.'
            $result = ($read.Result | ConvertFrom-Json).result.content[0].text | ConvertFrom-Json
            Assert-E2E ($result.state -eq 'Pending') 'Concurrent request was lost.'
        }
        $pending = Invoke-RestMethod "$uiUrl/api/pending"
        Assert-E2E (@($pending.requestId | Sort-Object -Unique).Count -eq 6) 'Expected six distinct pending requests.'
    }
    $page = Invoke-WebRequest "$uiUrl/" -WebSession $uiSession
    $csrf = [regex]::Match($page.Content, 'name="csrf"\s+value="([^"]+)"').Groups[1].Value
    if (!$csrf) { $csrf = [regex]::Match($page.Content, "name='csrf'\s+value='([^']+)'").Groups[1].Value }
    $csrf = [Net.WebUtility]::HtmlDecode($csrf)
    Assert-E2E ([bool]$csrf) 'Approval form lacked CSRF token.'
    if ($Browser) { Invoke-E2EBrowser 'approve' $request.requestId }
    else {
        $null = Invoke-WebRequest "$uiUrl/approve/$($request.requestId)" -Method Post -WebSession $uiSession -Headers @{ Origin = $uiUrl } -Body @{ csrf = $csrf; ttlSeconds = '300'; reusable = 'true' }
    }
    $approved = Invoke-E2EMcp $mcpA 'access_status' @{ id = $request.requestId }
    $consent = $approved.consentId
    if (!$consent) {
        $access = Invoke-E2EMcp $mcpA 'access_list'
        $consent = @($access.grants | Where-Object { $_.requestId -eq $request.requestId -and $_.isConsent })[0].id
    }
    Assert-E2E ([bool]$consent) 'UI did not issue reusable consent.'
    $run1 = Invoke-E2EMcp $mcpA 'process_run' @{ consent_id = $consent; execution_key = 'first' }
    $run2 = Invoke-E2EMcp $mcpA 'process_run' @{ consent_id = $consent; execution_key = 'second' }
    Assert-E2E ($run1.executionId -ne $run2.executionId) 'Repeated runs were not distinct.'
    foreach ($run in @($run1, $run2)) {
        $status = $null
        for ($i = 0; $i -lt 100; $i++) {
            $status = Invoke-E2EMcp $mcpA 'execution_status' @{ execution_id = $run.executionId }
            if ($status.state -notin @('Starting', 'Running')) { break }
            Start-Sleep -Milliseconds 50
        }
        Assert-E2E ($status.state -eq 'Completed' -and $status.stdout.Trim() -eq 'synthetic') 'Synthetic workload did not complete as expected.'
    }
    Assert-E2EMcpDenied $mcpB 'access_status' @{ id = $consent } 'principal_mismatch'
    Assert-E2EMcpDenied $mcpB 'access_status' @{ id = $request.requestId } 'principal_mismatch'
    Assert-E2EMcpDenied $mcpB 'process_run' @{ consent_id = $consent; execution_key = 'foreign' } 'principal_mismatch'
    Assert-E2EMcpDenied $mcpB 'execution_status' @{ execution_id = $run1.executionId } 'principal_mismatch'
    Assert-E2EMcpDenied $mcpB 'access_request' $requestArgs 'principal_mismatch'
    $requestArgs.session_id = $sessionB.sessionId
    $other = Invoke-E2EMcp $mcpB 'access_request' $requestArgs
    Assert-E2E ($other.state -eq 'Pending') 'Other conversation inherited consent.'
    if ($Browser) {
        Invoke-E2EBrowser 'revoke' $consent
        $created = Invoke-E2EMcp $mcpA 'profiles_list' | Where-Object displayName -eq 'Wizard access'
        Assert-E2E ([bool]$created) 'Wizard profile missing from MCP.'
        $found = Invoke-E2EMcp $mcpA 'profile_find' @{service='TRACKER'; name='wizard access'; permissions=@('tickets:read')}
        Assert-E2E ($found.resource_id -eq $created.id -and $found.candidates[0].purpose -eq 'Ticket lookup for project ABC' -and $found.candidates[0].checkOnly -and $found.candidates[0].aliases.Count -eq 2) 'Missing wizard metadata.'
        Assert-E2ENoSecret ($found | ConvertTo-Json -Depth 10) 'synthetic-wizard-secret' 'MCP search'
        Assert-E2E ($created.endpoint -eq 'https://tickets.example.invalid') 'Host normalization failed.'
        $accessInput = @{ session_id = $sessionA.sessionId; resource_id = $created.id; operations = @('process.run'); requested_ttl_seconds = 60; delivery = 'ProcessEnv' }
        $testGrant = Invoke-E2EMcp $mcpA 'access_request' $accessInput
        $checkRun = Invoke-E2EMcp $mcpA 'process_run' @{ grant_id = $testGrant.grantId }
        for ($i = 0; $i -lt 100; $i++) {
            $result = Invoke-E2EMcp $mcpA 'execution_status' @{ execution_id = $checkRun.executionId }
            if ($result.state -notin @('Starting', 'Running')) { break }
            Start-Sleep -Milliseconds 50
        }
        Assert-E2E ($result.state -eq 'Completed' -and !$result.stdout) 'Wizard credential handoff failed.'
        Write-Host 'PASS wizard profile discovery and execution'
    }
    else {
        $null = Invoke-WebRequest "$uiUrl/manage/revoke" -Method Post -WebSession $uiSession -Headers @{ Origin = $uiUrl } -Body @{ csrf = $csrf; id = $consent; confirm = 'yes' }
    }
    Assert-E2EMcpDenied $mcpA 'process_run' @{ consent_id = $consent; execution_key = 'after-release' } 'grant_inactive'
    $registryPath = Join-Path $homeDir 'resources.json'
    $originalJson = [IO.File]::ReadAllText($registryPath)
    $revision = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($originalJson)))
    $editedProfiles = $originalJson | ConvertFrom-Json
    $unsafeName = '<script>alert("e2e")</script>'
    ($editedProfiles | Where-Object id -eq 'prod/read').displayName = $unsafeName
    . (Join-Path $PSScriptRoot 'typed-e2e.ps1')
    $fixtures = New-TypedFixture
    $editedProfiles += @(New-TypedProfiles)
    $editedJson = ConvertTo-Json -InputObject @($editedProfiles) -Depth 20
    $settingsBody = @{ csrf = $csrf; id = $revision; confirm = 'yes'; json = $editedJson }
    Assert-E2EPost '/manage/settings' (Copy-E2EBody $settingsBody @{ confirm = '' }) 400 @{ Origin = $uiUrl }
    Assert-E2EPost '/manage/settings' (Copy-E2EBody $settingsBody @{ json = '{ invalid json' }) 400 @{ Origin = $uiUrl }
    Assert-E2E ([IO.File]::ReadAllText($registryPath) -ceq $originalJson) 'Rejected settings changed the registry.'
    Assert-E2E ((Invoke-E2EMcp $mcpB 'access_status' @{ id = $other.requestId }).state -eq 'Pending') 'Rejected settings cancelled a request.'
    $null = Invoke-WebRequest "$uiUrl/manage/settings" -Method Post -WebSession $uiSession -Headers @{ Origin = $uiUrl } -Body $settingsBody
    Import-TypedFixture
    $updated = @(Invoke-E2EMcp $mcpA 'profiles_list')
    Assert-E2E ([bool]($updated | Where-Object { $_.id -eq 'prod/read' -and $_.displayName -eq $unsafeName })) 'Registry edit was not reflected in discovery.'
    $dashboard = Invoke-WebRequest "$uiUrl/" -WebSession $uiSession
    Assert-E2E (!$dashboard.Content.Contains($unsafeName) -and $dashboard.Content.Contains('&lt;script&gt;')) 'Dashboard did not escape the profile name.'
    Assert-E2ENoSecret $dashboard.Content $fakeSecret 'dashboard'
    Assert-E2ENoSecret (Invoke-WebRequest "$uiUrl/api/pending" -WebSession $uiSession).Content $fakeSecret 'pending API'
    foreach ($auditFile in @(Get-ChildItem (Join-Path $homeDir 'audit') -File -Recurse)) {
        Assert-E2ENoSecret ([IO.File]::ReadAllText($auditFile.FullName)) $fakeSecret 'audit log'
    }
    $pendingStatus = Invoke-E2EMcp $mcpB 'access_status' @{ id = $other.requestId }
    Assert-E2E ($pendingStatus.state -eq 'Cancelled') 'Registry edit did not cancel the pending request.'
    $staleRejected = $false
    try { $null = Invoke-WebRequest "$uiUrl/manage/settings" -Method Post -WebSession $uiSession -Headers @{ Origin = $uiUrl } -Body $settingsBody }
    catch { $staleRejected = $_.Exception.Response.StatusCode -eq 400 }
    Assert-E2E $staleRejected 'Stale registry edit was accepted.'
    # Restart drops bound conversation tokens and all reusable consent.
    $broker.StandardInput.Close()
    if (!$broker.WaitForExit(10000) -or $broker.ExitCode -ne 0) { throw 'Broker failed graceful shutdown.' }
    $broker = Start-E2EProcess 'CredentialBroker.BrokerHost'
    $ready = $false
    for ($i = 0; $i -lt 50; $i++) {
        if ($broker.HasExited) { throw 'Broker failed during restart.' }
        try { $null = Invoke-E2ECli @('health'); $ready = $true; break } catch { Start-Sleep -Milliseconds 200 }
    }
    Assert-E2E $ready 'Broker did not restart.'
    Assert-E2EMcpDenied $mcpA 'access_status' @{ id = $consent } 'client_auth_failed'
    $newBinding = Invoke-E2ECli @('client','bind','e2e-agent','conversation-a')
    $fresh = Start-E2EProcess 'CredentialBroker.Mcp' $newBinding.clientToken
    $newSession = Invoke-E2EMcp $fresh 'session_open' @{ project = 'demo'; conversation_id = 'conversation-a' }
    Test-TypedFixture
    $output = Invoke-E2ECli @('exec','typed/Token','LocalTest','demo') $newBinding.clientToken
    Assert-E2E ($output.Trim() -eq 'verified') 'CLI exec failed'
    $requestArgs.session_id = $newSession.sessionId
    $newRequest = Invoke-E2EMcp $fresh 'access_request' $requestArgs
    Assert-E2E ($newRequest.state -eq 'Pending') 'Restart retained reusable consent.'
    $once = Invoke-E2ECli @('approve', $newRequest.requestId, '120')
    Assert-E2E (!$once.isConsent) 'CLI accidentally granted reusable access.'
    $afterRestart = Invoke-E2EMcp $fresh 'process_run' @{ grant_id = $once.id }
    for ($i = 0; $i -lt 200; $i++) {
        $status = Invoke-E2EMcp $fresh 'execution_status' @{ execution_id = $afterRestart.executionId }
        if ($status.state -notin @('Starting', 'Running')) { break }
        Start-Sleep -Milliseconds 50
    }
    Assert-E2E ($status.state -eq 'Completed' -and $status.stdout.Trim() -eq 'synthetic') 'Vault could not be reopened after broker restart.'
    Assert-E2EMcpDenied $fresh 'process_run' @{ grant_id = $once.id } 'grant_consumed'
    $legacy = Start-E2EProcess 'CredentialBroker.Mcp' $paired.clientToken
    $legacySession = Invoke-E2EMcp $legacy 'session_open' @{ project = 'demo' }
    Assert-E2E (!$legacySession.verifiedConversation) 'Legacy client unexpectedly received verified context.'
    Write-Host "PASS broker, CLI pairing, MCP discovery, UI approval, isolation, restart, $Protector vault and legacy session"
} finally {
    if ($IsWindows) { $env:CB_PIPE_INSTANCE = $previousPipe; if ($queueSignal) { $queueSignal.Dispose() } }
    if ($broker -and !$broker.HasExited) { $broker.StandardInput.Close(); $null = $broker.WaitForExit(5000) }
    foreach ($child in $children) {
        try { if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() } } catch {}
        $child.Dispose()
    }
    if (Test-Path -LiteralPath $homeDir) {
        $resolved = (Resolve-Path -LiteralPath $homeDir).Path
        $expected = [IO.Path]::GetFullPath($homeDir)
        if ($resolved -eq $expected) { Remove-Item -LiteralPath $resolved -Recurse -Force }
    }
}
