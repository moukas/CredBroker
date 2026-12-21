# Run in a child scope of the isolated e2e fixture.
$headers = @{ Origin = $uiUrl; 'X-CB-UI' = '1' }
function Submit-Decision($Path, $Body) {
    $response = Invoke-WebRequest "$uiUrl$Path" -Method Post -WebSession $uiSession -Headers $headers -Body $Body
    Assert-E2E ($response.StatusCode -eq 204) "Decision failed: $Path"
}
function Get-Change($Id) {
    Invoke-E2EMcp $mcpA 'credential_change_status' @{request_id=$Id}
}
function Test-Delivery($Resource) {
    $access = Invoke-E2EMcp $mcpA 'access_request' @{
        session_id=$sessionA.sessionId; resource_id=$Resource; operations=@('process.run')
        requested_ttl_seconds=120; delivery='ProcessEnv'
    }
    Assert-E2E ($access.state -eq 'Pending') 'Saving implicitly granted access.'
    $once = Invoke-E2ECli @('approve',$access.requestId,'120')
    $run = Invoke-E2EMcp $mcpA 'process_run' @{grant_id=$once.id}
    for ($i=0; $i -lt 200; $i++) {
        $result = Invoke-E2EMcp $mcpA 'execution_status' @{execution_id=$run.executionId}
        if ($result.state -notin @('Starting','Running')) { break }
        Start-Sleep -Milliseconds 50
    }
    Assert-E2E ($result.state -eq 'Completed' -and !$result.stdout -and !$result.stderr) 'Password delivery or output suppression failed.'
}
$keys = Invoke-E2EMcp $mcpA 'env_suggest' @{}
Assert-E2E ($keys.configured -and ($keys.keys -join ',') -eq 'APP_PASSWORD') 'Incorrect dotenv suggestions.'
Assert-E2ENoSecret ($keys | ConvertTo-Json) 'Synthetic!241-test' 'suggestions'
$new = @{session_id=$sessionA.sessionId; source='generate'; service='fixture'; name='Installer'; environment='Dev'; length=32}
$proposal = Invoke-E2EMcp $mcpA 'credential_propose' $new
$id = $proposal.requestId
Assert-E2E ((Get-Change $id).state -eq 'Pending') 'Unexpected proposal state.'
Assert-E2EMcpDenied $mcpB 'credential_change_status' @{request_id=$id} 'principal_mismatch'
$body = (Invoke-WebRequest "$uiUrl/" -WebSession $uiSession).Content
Assert-E2E ($body.Contains("/proposal/$id")) 'Missing proposal detail.'
Assert-E2EPost "/proposal/$id" @{csrf='bad';confirm='yes'} 403 $headers
Assert-E2EPost "/proposal/$id" @{csrf=$csrf;checkOnly='yes'} 400 $headers
Submit-Decision "/deny/$id" @{csrf=$csrf}
Assert-E2EPost "/proposal/$id" @{csrf=$csrf;confirm='yes';checkOnly='yes'} 409 $headers
Assert-E2E ((Get-Change $id).state -eq 'Denied') 'Failed denial.'
$proposal = Invoke-E2EMcp $mcpA 'credential_propose' $new
$id = $proposal.requestId
$marker = (Join-Path $homeDir 'generated.checked').Replace("'","''")
$script = @'
$p=$env:PASSWORD
if (Test-Path -LiteralPath 'MARKER') {
    if ($p -cne 'Synthetic!241-test') { exit 3 }
} else {
    if ($p.Length -ne 32 -or $p -cnotmatch '[a-z]' -or $p -cnotmatch '[A-Z]' -or $p -notmatch '[0-9]' -or $p -notmatch '[^a-zA-Z0-9]') { exit 2 }
    [IO.File]::WriteAllText('MARKER','ok')
}
Write-Output 'must be suppressed'
[Console]::Error.WriteLine('also suppressed')
'@
$installer = Join-Path $homeDir 'install.ps1'
Set-Content -LiteralPath $installer -Value $script.Replace('MARKER',$marker)
Submit-Decision "/proposal/$id" @{csrf=$csrf;confirm='yes';executable=(Get-Process -Id $PID).Path;arguments="-NoProfile`n-NonInteractive`n-File`n$installer"}
$saved = Get-Change $id
Assert-E2E ($saved.state -eq 'Saved' -and !!$saved.resourceId) 'Missing created profile.'
Test-Delivery $saved.resourceId
Assert-E2E (Test-Path $marker) 'Installer did not run.'
$replace = @{session_id=$sessionA.sessionId; source='dotenv'; env_key='APP_PASSWORD'; resource_id=$saved.resourceId; model_exposed=$true}
$stale = Invoke-E2EMcp $mcpA 'credential_propose' $replace
$update = Invoke-E2EMcp $mcpA 'credential_propose' $replace
Submit-Decision "/proposal/$($update.requestId)" @{csrf=$csrf;confirm='yes'}
Assert-E2EPost "/proposal/$($stale.requestId)" @{csrf=$csrf;confirm='yes'} 409 $headers
Assert-E2E ((Get-Change $stale.requestId).state -eq 'Failed') 'Stale proposal was accepted.'
$changed = Get-Change $update.requestId
Assert-E2E ($changed.state -eq 'Saved' -and $changed.resourceId -eq $saved.resourceId) 'Update failed.'
Test-Delivery $saved.resourceId
$body = (Invoke-WebRequest "$uiUrl/" -WebSession $uiSession).Content
Assert-E2E ($body.Contains('Doporučena výměna')) 'Missing rotation warning.'
Assert-E2ENoSecret ($body + ($changed | ConvertTo-Json)) 'Synthetic!241-test' 'proposal UI and status'
$embedded = @{session_id=$sessionA.sessionId; source='project'; file_name='settings.py'; line=2; column=8; char_count=18; resource_id=$saved.resourceId}
Assert-E2EMcpDenied $mcpA 'credential_propose' (Copy-E2EBody $embedded @{file_name='../settings.py'}) 'invalid_proposal'
$project = Invoke-E2EMcp $mcpA 'credential_propose' $embedded
if ($Browser) { Invoke-E2EBrowser 'project' $project.requestId }
else { Submit-Decision "/proposal/$($project.requestId)" @{csrf=$csrf;confirm='yes';projectLiteral='Synthetic!241-test'} }
Assert-E2E ((Get-Change $project.requestId).state -eq 'Saved') 'Project import failed.'
Test-Delivery $saved.resourceId
$body = (Invoke-WebRequest "$uiUrl/" -WebSession $uiSession).Content
Assert-E2E ($body.Contains('Doporučena výměna')) 'Project imports must always recommend rotation.'
Write-Host 'PASS  MCP proposals, denial, generation, replacement and process delivery'
