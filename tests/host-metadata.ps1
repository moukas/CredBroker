# Loaded by e2e.ps1 against a disposable vault only.
function Invoke-HostCall($Chat, $Tool, $Fields, $Denied = '', $Override = $null) {
    $metadata = @{}
    if ($null -ne $Override) { $metadata = $Override }
    elseif ($kind -eq 'claude') {
        $call = 'toolu_' + [guid]::NewGuid().ToString('N')
        $hook = Start-E2EProcess 'CredentialBroker.Mcp' '' '--claude-hook' $client
        $data = @{ hook_event_name = 'PreToolUse'; tool_name = "mcp__credbroker__$Tool"; session_id = $Chat; tool_use_id = $call }
        $hook.StandardInput.WriteLine(($data | ConvertTo-Json -Compress))
        $hook.StandardInput.Close()
        Assert-E2E ($hook.WaitForExit(15000) -and $hook.ExitCode -eq 0) 'Claude hook failed'
        $metadata['claudecode/toolUseId'] = $call
        $script:lastClaude = $metadata
    } else { $metadata[$keys[$kind]] = $Chat }
    $message = @{ jsonrpc = '2.0'; id = 1; method = 'tools/call'; params = @{ name = $Tool; arguments = $Fields; _meta = $metadata } }
    $mcp.StandardInput.WriteLine(($message | ConvertTo-Json -Depth 10 -Compress))
    $mcp.StandardInput.Flush()
    $read = $mcp.StandardOutput.ReadLineAsync()
    Assert-E2E ($read.Wait(15000)) "$kind $Tool timeout"
    $response = $read.Result | ConvertFrom-Json
    if ($Denied) {
        Assert-E2E ($response.error.message -like "$Denied*") "Expected $Denied for $kind $Tool, got $($response.error.message)"
        return
    }
    Assert-E2E (!$response.error) "$kind $Tool failed $($response.error.message)"
    return ($response.result.content[0].text | ConvertFrom-Json)
}

$keys = @{ vscode='vscode.conversationId'; opencode='credbroker/opencodeSessionId'; copilot='credbroker/copilotSessionId'; custom='credbroker/sessionId' }
foreach ($kind in 'vscode','opencode','copilot','custom','claude') {
    $client = "test-$kind"
    $pair = Invoke-E2ECli @('client','pair',$client,'--host',$kind)
    if ($kind -eq 'claude') {
        [IO.File]::WriteAllText((Join-Path $homeDir 'claude.token'), $pair.clientToken)
    }
    $mcp = Start-E2EProcess 'CredentialBroker.Mcp' $pair.clientToken "--host $kind" $client
    $wrong = Start-E2EProcess 'CredentialBroker.Mcp' $pair.clientToken '--codex-threads' $client
    $wrong.StandardInput.WriteLine((@{jsonrpc='2.0'; id=1; method='tools/call'; params=@{name='access_list'; _meta=@{threadId=[guid]::NewGuid().ToString()}}} | ConvertTo-Json -Compress -Depth 6))
    $wrong.StandardInput.Close()
    $read = $wrong.StandardOutput.ReadLineAsync()
    Assert-E2E ($read.Wait(15000) -and ($read.Result | ConvertFrom-Json).error.message -like 'host_not_enabled*') 'Cross-host token accepted'
    $chats = @([guid]::NewGuid().ToString(),[guid]::NewGuid().ToString())
    if ($kind -eq 'vscode') { $chats = @("vscode-chat://local/$($chats[0])","vscode-chat://local/$($chats[1])") }
    if ($kind -eq 'opencode') { $chats = @('ses_abc001','ses_abc002') }
    $sessions = @()
    $grants = @()
    foreach ($chat in $chats) {
        $session = Invoke-HostCall $chat session_open @{ project='demo' }
        Assert-E2E $session.verifiedConversation "$kind session unverified"
        $sessions += $session.sessionId
        $request = Invoke-HostCall $chat access_request @{ session_id=$session.sessionId; resource_id='prod/read'; operations=@('process.run','read'); requested_ttl_seconds=180; delivery='ProcessEnv'; reusable=$true; idempotency_key='same-key' }
        Assert-E2E ($request.state -eq 'Pending') "$kind bypassed approval"
        $grant = Invoke-E2ECli @('approve',$request.requestId,'120','--reusable')
        Assert-E2E $grant.isConsent "$kind consent missing"
        $grants += $grant.id
    }
    Assert-E2E ($grants[0] -ne $grants[1]) "$kind consent shared"
    if ($kind -eq 'claude') { Invoke-HostCall $chat access_request @{} 'invalid_thread' $script:lastClaude }
    Invoke-HostCall $chat session_open @{project='demo'; conversation_id=$chats[0]; _meta=@{threadId=$chats[0]}} 'invalid_thread' @{}
    foreach ($i in 0,1) {
        $chat = $chats[$i]
        $other = $grants[1-$i]
        Invoke-HostCall $chat access_status @{ id=$other } 'principal_mismatch'
        Invoke-HostCall $chat process_run @{consent_id=$other; execution_key='same-run'} 'principal_mismatch'
        Invoke-HostCall $chat access_release @{consent_id=$other} 'principal_mismatch'
        Invoke-HostCall $chat session_close @{session_id=$sessions[1-$i]} 'principal_mismatch'
        $own = Invoke-HostCall $chat access_list @{}
        Assert-E2E ($grants[$i] -in $own.grants.id -and $other -notin $own.grants.id) "$kind inventory leak"
        $run = Invoke-HostCall $chat process_run @{consent_id=$grants[$i]; execution_key='same-run'}
        Invoke-HostCall $chats[1-$i] execution_status @{execution_id=$run.executionId} 'principal_mismatch'
        for ($j = 0; $j -lt 50; $j++) {
            $state = Invoke-HostCall $chat execution_status @{execution_id=$run.executionId}
            if ($state.state -eq 'Completed') { break }
            Start-Sleep -Milliseconds 100
        }
        Assert-E2E ($state.state -eq 'Completed' -and $state.stdout.Trim() -eq 'synthetic') "$kind process failed"
    }
    $mcp.StandardInput.Close()
    $null = Invoke-E2ECli @('client','revoke',$client)
    Write-Host "PASS $kind two chats on shared MCP, grant isolation, metadata and host pairing"
}
