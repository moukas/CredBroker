# Dot-sourced by e2e.ps1 in the disposable broker environment.
function New-TypedFixture {
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    $req = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
        'CN=test.invalid', $rsa, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $now = [DateTimeOffset]::UtcNow
    $cert = $req.CreateSelfSigned($now.AddMinutes(-1), $now.AddDays(1))
    try {
        $pfx = $cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pkcs12, $fakeSecret)
        $ssh = $rsa.ExportRSAPrivateKeyPem()
        $generator = Get-Command ssh-keygen -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($generator) {
            $keyFile = Join-Path $homeDir 'synthetic_ed25519'
            & $generator.Source -q -t ed25519 -N 'synthetic-fixture-only' -C 'test@example.invalid' -f $keyFile
            Assert-E2E ($LASTEXITCODE -eq 0) 'Could not generate an isolated OpenSSH fixture.'
            $ssh = [IO.File]::ReadAllText($keyFile)
            Assert-E2E ($ssh.StartsWith('-----BEGIN OPENSSH PRIVATE KEY-----')) 'Unexpected OpenSSH fixture.'
            Write-Host 'Testing native OpenSSH Ed25519 storage and delivery denial'
        }
        return [ordered]@{
            Token = @{ token = $fakeSecret }
            Password = @{ password = "  heslo-ž-$fakeSecret  " }
            UsernamePassword = @{ username = 'test-uživatel'; password = $fakeSecret }
            ApiKey = @{ apiKey = "api+$fakeSecret=" }
            ConnectionString = @{ connectionString = "Server=example.invalid;Password=$fakeSecret" }
            SshPrivateKey = $(if ($generator) { @{ privateKey = $ssh; passphrase = 'synthetic-fixture-only' } }
                else { @{ privateKey = $ssh } })
            Pfx = @{ pfxBase64 = [Convert]::ToBase64String($pfx); password = $fakeSecret }
            Pem = @{ certificate = $cert.ExportCertificatePem(); privateKey = $rsa.ExportPkcs8PrivateKeyPem() }
            OAuthClient = @{ clientId = 'client-test'; clientSecret = $fakeSecret }
            OAuthRefresh = @{ refreshToken = "refresh-$fakeSecret" }
            OAuthTokens = @{ accessToken = "access-$fakeSecret"; refreshToken = "refresh-$fakeSecret" }
            ServiceAccountJson = @{ json = "{`n  `"type`":`"service_account`", `"private_key`":`"$fakeSecret`"`n}" }
        }
    } finally { $cert.Dispose(); $rsa.Dispose() }
}

function New-TypedProfiles {
    $platform = if ($IsWindows) { 'windows' } elseif ($IsLinux) { 'linux' } else { 'macos' }
    foreach ($kind in $fixtures.Keys) {
        $spec = $help.credentialKinds | Where-Object Kind -CEQ $kind
        Assert-E2E ($null -ne $spec) "Missing help for $kind"
        $checks = foreach ($key in $fixtures[$kind].Keys) {
            $variable = ($spec.fields | Where-Object Name -CEQ $key).environmentVariable
            Assert-E2E ($variable -cmatch '^[A-Z_]+[A-Z_0-9]*$') "Missing variable for $kind"
            $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($fixtures[$kind][$key])))
            "if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(`$env:$variable))) -cne '$digest') { exit 3 }"
        }
        $code = "`$ErrorActionPreference='Stop'`n" + ($checks -join "`n") + "`nWrite-Output verified"
        $cmd = @{ executable = (Get-Process -Id $PID).Path; fixedArguments = @('-NoProfile','-NonInteractive','-EncodedCommand',
            [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))) }
        @{
            id = "typed/$kind"; displayName = $kind; environment = 'LocalTest'; credentialKind = $kind
            allowedOperations = @('process.run'); allowedDeliveries = @('ProcessEnv'); approvalMode = 'Auto'
            processProfile = @{ platforms = @{ $platform = $cmd }; credentialReference = "vault/typed/$kind" }
        }
    }
}

function Import-TypedFixture {
    foreach ($kind in $fixtures.Keys) {
        $form = @{ kind = $kind; owner = 'demo'; id = "vault/typed/$kind"; confirm = 'yes'; csrf = $csrf; ttl = '1800' }
        if ($kind -in @('Pfx','Pem')) { $form.Remove('ttl') }
        foreach ($key in $fixtures[$kind].Keys) { $form["field.$key"] = $fixtures[$kind][$key] }
        if ($kind -eq 'UsernamePassword') {
            Assert-E2EPost '/manage/credential' (Copy-E2EBody $form @{ csrf = 'wrong' }) 403 @{ Origin = $uiUrl }
            Assert-E2EPost '/manage/credential' (Copy-E2EBody $form @{ 'field.password' = '' }) 400 @{ Origin = $uiUrl }
        }
        $payload = @{ Body = $form }
        if ($kind -eq 'Pfx') {
            $file = Join-Path $homeDir 'synthetic.pfx'
            [IO.File]::WriteAllBytes($file, [Convert]::FromBase64String($form['field.pfxBase64']))
            $form.Remove('field.pfxBase64')
            $form['file.pfxBase64'] = Get-Item -LiteralPath $file
            $payload = @{ Form = $form }
        }
        $response = Invoke-WebRequest "$uiUrl/manage/credential" -Method Post -WebSession $uiSession -Headers @{ Origin = $uiUrl } @payload
        Assert-E2ENoSecret $response.Content $fakeSecret "UI import $kind"
    }
}

function Test-TypedFixture {
    foreach ($kind in $fixtures.Keys) {
        $profile = Invoke-E2EMcp $fresh 'profile_describe' @{ profile_id = "typed/$kind" }
        Assert-E2E ($profile.credentialKind -ceq $kind) "Invalid discovery for $kind"
        if ($kind -in @('Pfx','Pem')) {
            Assert-E2E ([bool]$profile.credentialExpiresAt) "Missing certificate expiration for $kind"
        }
        Assert-E2ENoSecret ($profile | ConvertTo-Json -Depth 15) 'vault/typed/' 'MCP profile'
        if ($kind -in @('Pfx','Pem','OAuthClient','OAuthRefresh','OAuthTokens','SshPrivateKey','ServiceAccountJson')) {
            Assert-E2E ($profile.requiresMigration -and !$profile.processExecutionImplemented) "Missing warning for $kind"
            Assert-E2EMcpDenied $fresh 'access_request' @{
                session_id = $newSession.sessionId; resource_id = $profile.id; operations = @('process.run')
                requested_ttl_seconds = 120; delivery = 'ProcessEnv'
            } 'access_denied'
            Write-Host "PASS protected $kind blocked after restart"
            continue
        }
        Assert-E2E ($profile.credentialFields.Count -gt 0) "Missing delivery mapping for $kind"
        $grant = Invoke-E2EMcp $fresh 'access_request' @{
            session_id = $newSession.sessionId; resource_id = $profile.id; operations = @('process.run')
            requested_ttl_seconds = 120; delivery = 'ProcessEnv'
        }
        $run = Invoke-E2EMcp $fresh 'process_run' @{ grant_id = $grant.grantId }
        for ($i = 0; $i -lt 200; $i++) {
            $status = Invoke-E2EMcp $fresh 'execution_status' @{ execution_id = $run.executionId }
            if ($status.state -notin @('Starting', 'Running')) { break }
            Start-Sleep -Milliseconds 50
        }
        Assert-E2E ($status.state -eq 'Completed' -and $status.exitCode -eq 0 -and $status.stdout.Trim() -ceq 'verified') "Wrong values for $kind"
        Write-Host "PASS UI import, encrypted restart, MCP and exact process values for $kind"
    }
}
