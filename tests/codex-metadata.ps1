# Called with the isolated e2e.ps1 fixture. Exercise raw MCP framing independently of Codex.
function Invoke-ThreadProbe($Process, [string]$Metadata, [string]$ErrorCode) {
    $payload = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{' + $Metadata +
        '"name":"session_open","arguments":{"project":"demo","_meta":{"threadId":"00000000-0000-0000-0000-000000000001"}}}}'
    $Process.StandardInput.WriteLine($payload)
    $Process.StandardInput.Flush()
    $read = $Process.StandardOutput.ReadLineAsync()
    if (!$read.Wait(15000)) { throw 'Thread metadata check timed out.' }
    $response = $read.Result | ConvertFrom-Json
    if ($ErrorCode) {
        Assert-E2E ($response.error.message -like "$ErrorCode*") "Expected $ErrorCode from thread probe."
    } else {
        $session = $response.result.content[0].text | ConvertFrom-Json
        Assert-E2E ($session.verifiedConversation -eq $true) 'Missing verified thread'
        return $session.sessionId
    }
}

$thread = [guid]::NewGuid().ToString()
$meta = '"_meta":{"threadId":"' + $thread + '"},'
$legacy = Start-E2EProcess 'CredentialBroker.Mcp' $paired.clientToken '--codex-threads'
Invoke-ThreadProbe $legacy $meta 'host_not_enabled'
$legacy.StandardInput.Close()
$hostPair = Invoke-E2ECli @('client','pair','codex-test','--codex-threads')
$first = Start-E2EProcess 'CredentialBroker.Mcp' $hostPair.clientToken '--codex-threads' 'codex-test'
$second = Start-E2EProcess 'CredentialBroker.Mcp' $hostPair.clientToken '--codex-threads' 'codex-test'
foreach ($invalid in @('', '"_meta":{},', '"_meta":{"threadId":"fake"},', '"_meta":{"threadId":null},',
    '"_meta":{"threadId":"00000000-0000-0000-0000-000000000000"},', ($meta + $meta),
    ('"_meta":{"threadId":"' + $thread + '","threadId":"' + $thread + '"},'))) {
    Invoke-ThreadProbe $first $invalid 'invalid_thread'
}
$sid = Invoke-ThreadProbe $first $meta ''
Invoke-ThreadProbe $first '' 'invalid_thread'
Invoke-ThreadProbe $first ('"_meta":{"threadId":"' + [guid]::NewGuid() + '"},') 'thread_mismatch'
$other = Invoke-ThreadProbe $second $meta ''
Assert-E2E ($sid -ne $other) 'Same thread ID recovered a previous session'
$probe = '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{' + $meta +
    '"name":"session_close","arguments":{"session_id":"' + $sid + '"}}}'
$second.StandardInput.WriteLine($probe)
$second.StandardInput.Flush()
$read = $second.StandardOutput.ReadLineAsync()
Assert-E2E ($read.Wait(15000) -and ($read.Result | ConvertFrom-Json).error.message -like 'principal_mismatch*') 'Replayed thread ID could close another session'
$null = Invoke-E2ECli @('client','revoke','codex-test')
Invoke-ThreadProbe $first $meta 'client_not_paired'
$first.StandardInput.Close()
$second.StandardInput.Close()
Write-Host 'PASS Codex metadata, pinned process, same-ID reconnect isolation and unpairing'
