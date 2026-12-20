#requires -Version 7.0
Set-StrictMode -Version Latest

function Invoke-CBCall {
    param([Parameter(Mandatory)][string]$Method, [hashtable]$Payload = @{})
    $cli = $env:CB_CLI_PATH
    if ([string]::IsNullOrWhiteSpace($cli)) {
        $cli = (Get-Command CredentialBroker.Cli -CommandType Application -ErrorAction Stop).Source
    }
    $json = ConvertTo-Json -InputObject $Payload -Depth 20 -Compress
    if ([IO.Path]::GetExtension($cli) -eq '.dll') {
        $result = $json | & dotnet $cli call $Method
    } else {
        $result = $json | & $cli call $Method
    }
    if ($LASTEXITCODE -ne 0) { throw "Broker call '$Method' failed." }
    ($result -join "`n") | ConvertFrom-Json -Depth 50
}

function Get-CBServer {
    [CmdletBinding()]
    param()
    Invoke-CBCall -Method 'resources.list' |
        Group-Object -Property serverId | ForEach-Object {
            [pscustomobject]@{ ServerId = $_.Name; Endpoint = $_.Group[0].endpoint }
        }
}

function Get-CBProfile {
    [CmdletBinding()]
    param([string]$ServerId, [string]$ProfileId)
    Invoke-CBCall -Method 'resources.list' | Where-Object {
        (-not $ServerId -or $_.serverId -eq $ServerId) -and
        (-not $ProfileId -or $_.profileId -eq $ProfileId)
    }
}

function Revoke-CBAccess {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory, ValueFromPipeline)][string]$AccessId)
    process {
        if ($PSCmdlet.ShouldProcess($AccessId, 'Release broker access')) {
            Invoke-CBCall -Method 'access.release' -Payload @{ grantId = $AccessId }
        }
    }
}

function Invoke-CBProcess {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ProfileId,
        [string]$Project = 'powershell',
        [ValidateRange(1,604800)][int]$TtlSeconds = 300,
        [ValidateRange(1,86400)][int]$WaitSeconds = 300
    )
    $session = Invoke-CBCall -Method 'session.open' -Payload @{ project = $Project }
    try {
        $request = Invoke-CBCall -Method 'access.request' -Payload @{
            sessionId = $session.sessionId; resourceId = $ProfileId
            operations = @('process.run'); requestedTtlSeconds = $TtlSeconds
            delivery = 'ProcessEnv'; reason = 'PowerShell process invocation'
        }
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds($WaitSeconds)
        $grant = $request.grantId
        while (-not $grant -and $request.state -eq 'Pending') {
            if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'Approval timed out.' }
            Start-Sleep -Seconds 1
            $status = Invoke-CBCall -Method 'access.status' -Payload @{ id = $request.requestId }
            $request.state = $status.state
            if ($status.state -eq 'Approved') {
                $inventory = Invoke-CBCall -Method 'access.list'
                $grant = $inventory.grants | Where-Object { $_.requestId -eq $request.requestId -and -not $_.isConsent } |
                    Select-Object -First 1 -ExpandProperty id
            }
        }
        if (-not $grant) { throw "Access was not granted. State: $($request.state)" }
        $execution = Invoke-CBCall -Method 'process.run' -Payload @{ grantId = $grant }
        do {
            if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'Process wait timed out.' }
            Start-Sleep -Seconds 1
            $status = Invoke-CBCall -Method 'execution.status' -Payload @{ executionId = $execution.executionId }
        } while ($status.state -in @('Starting', 'Running'))
        $status
    } finally {
        if ($session.sessionId) {
            Invoke-CBCall -Method 'session.close' -Payload @{ sessionId = $session.sessionId } | Out-Null
        }
    }
}

function Get-CBScriptValue {
    param([Parameter(Mandatory)][string]$Mode)
    if ($env:CB_SCRIPT_MODE -ne $Mode) { throw "This function requires an approved $Mode script." }
    $token = $env:CB_SCRIPT_TOKEN
    $password = $env:CB_SCRIPT_PASSWORD
    $username = $env:CB_SCRIPT_USERNAME
    Remove-Item Env:CB_SCRIPT_MODE,Env:CB_SCRIPT_TOKEN,Env:CB_SCRIPT_PASSWORD,Env:CB_SCRIPT_USERNAME -ErrorAction SilentlyContinue
    if ($Mode -eq 'Token') {
        if ([string]::IsNullOrEmpty($token)) { throw 'Script token is missing.' }
        ConvertTo-SecureString $token -AsPlainText -Force
    } else {
        if ([string]::IsNullOrEmpty($username) -or [string]::IsNullOrEmpty($password)) { throw 'Script credential is missing.' }
        [pscredential]::new($username, (ConvertTo-SecureString $password -AsPlainText -Force))
    }
}

function Get-CBToken {
    [CmdletBinding()]
    param()
    Get-CBScriptValue -Mode 'Token'
}

function Get-CBCredential {
    [CmdletBinding()]
    param()
    Get-CBScriptValue -Mode 'Credential'
}

Export-ModuleMember -Function Get-CBServer,Get-CBProfile,Invoke-CBProcess,Revoke-CBAccess,Get-CBToken,Get-CBCredential
