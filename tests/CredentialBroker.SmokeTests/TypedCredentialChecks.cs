using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.SmokeTests;

internal static class TypedCredentialChecks
{
    public static void Register(List<(string Name, Func<Task> Run)> tests)
    {
        tests.Add(("Typed credentials reach real processes with exact field values", ProcessDelivery));
        tests.Add(("Typed PowerShell credentials retain exact values", ScriptDelivery));
        tests.Add(("Malformed credentials, incompatible profiles and TTL are rejected", RejectInvalid));
        tests.Add(("Invalid typed credentials and rotation fail safely", ValidationAndRotation));
    }

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string PowerShellPath()
    {
        var name = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(p => Path.Combine(p, name)).FirstOrDefault(File.Exists) is { } path
            ? Path.GetFullPath(path)
            : throw new InvalidOperationException("This suite requires PowerShell 7 (pwsh on PATH).");
    }

    internal static Dictionary<string, string> Fields(string kind, bool optional)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=CredentialBroker smoke test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        const string password = "synthetic-päss-🔐-42";
        Dictionary<string, string> fields = kind.ToLowerInvariant() switch
        {
            "token" => new() { ["token"] = "synthetic-token-α-42" },
            "password" => new() { ["password"] = password },
            "usernamepassword" => new() { ["username"] = "synthetic-user-λ", ["password"] = password },
            "apikey" => new() { ["apiKey"] = "synthetic-api-key-β-42" },
            "connectionstring" => new() { ["connectionString"] = "Server=example.invalid;Password=synthetic-42" },
            "sshprivatekey" => new() { ["privateKey"] = optional
                ? rsa.ExportEncryptedPkcs8PrivateKeyPem(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000))
                : rsa.ExportRSAPrivateKeyPem() },
            "pfx" => new() { ["pfxBase64"] = Convert.ToBase64String(certificate.Export(X509ContentType.Pkcs12, optional ? password : null)), ["password"] = password },
            "pem" => new() { ["certificate"] = certificate.ExportCertificatePem(), ["privateKey"] = optional
                ? rsa.ExportEncryptedPkcs8PrivateKeyPem(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 10000))
                : rsa.ExportPkcs8PrivateKeyPem() },
            "oauthclient" => new() { ["clientId"] = "synthetic-client-γ", ["clientSecret"] = "synthetic-client-secret-42" },
            "oauthrefresh" => new() { ["refreshToken"] = "synthetic-refresh" },
            "oauthtokens" => new() { ["accessToken"] = "synthetic-access-δ", ["refreshToken"] = "synthetic-refresh-ε" },
            "serviceaccountjson" => new() { ["json"] = "{\"type\":\"service_account\",\"client_email\":\"test@example.invalid\"}" },
            _ => throw new InvalidOperationException("Unknown credential kind in test.")
        };
        if (optional && kind.Equals("sshprivatekey", StringComparison.OrdinalIgnoreCase))
            fields["passphrase"] = password;
        if (optional && kind.Equals("pem", StringComparison.OrdinalIgnoreCase))
            fields["passphrase"] = password;
        if (!optional && kind.Equals("pfx", StringComparison.OrdinalIgnoreCase))
            fields.Remove("password");
        if (!optional && kind.Equals("pem", StringComparison.OrdinalIgnoreCase))
            fields.Remove("privateKey");
        return fields;
    }

    private static async Task ProcessDelivery()
    {
        var executable = PowerShellPath();
        foreach (var spec in CredentialCatalog.Kinds)
        {
            var kind = spec.Kind.ToString();
            foreach (var optional in new[] { true, false })
            {
                var fields = Fields(kind, optional);
                var checks = new StringBuilder("$ErrorActionPreference = 'Stop'\n");
                foreach (var field in spec.Fields)
                {
                    if (fields.TryGetValue(field.Name, out var value))
                    {
                        checks.AppendLine($"$v = [Environment]::GetEnvironmentVariable('{field.EnvironmentVariable}')");
                        checks.AppendLine($"if ($null -eq $v -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($v))) -ne '{Digest(value)}') {{ throw 'Field mismatch.' }}");
                    }
                    else
                    {
                        if (!field.Optional) throw new InvalidOperationException("Missing required test field.");
                        checks.AppendLine($"if ($null -ne [Environment]::GetEnvironmentVariable('{field.EnvironmentVariable}')) {{ throw 'Unexpected optional field.' }}");
                    }
                }
                checks.AppendLine("'verified'");
                var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(checks.ToString()));
                var resource = Resource(kind, "demo/typed", new ProcessProfileDefinition
                {
                    CredentialReference = "demo/typed",
                    Platforms = new Dictionary<string, ProcessLaunchDefinition>
                    {
                        ["default"] = new() { Executable = executable, FixedArguments = ["-NoProfile", "-NonInteractive", "-EncodedCommand", encoded] }
                    }
                });
                var runtime = Runtime(resource);
                await runtime.PutCredentialAsync(new CredentialPutInput("demo/typed", kind, fields, "demo"));
                if (kind is "OAuthRefresh" or "OAuthTokens" or "OAuthClient" or "SshPrivateKey" or "ServiceAccountJson" or "Pem" or "Pfx")
                {
                    Require(runtime.ListResources().Single().RequiresMigration, "Expected migration warning.");
                    await ExpectError(() => Execute(runtime, resource, manual: false), "access_denied");
                    continue;
                }
                var result = await Execute(runtime, resource, manual: false);
                Require(result.State == ExecutionState.Completed && result.Stdout.Trim() == "verified",
                    $"Typed {kind} delivery failed (state {result.State}, exit {result.ExitCode}).");
            }
        }
    }

    private static async Task ScriptDelivery()
    {
        var executable = PowerShellPath();
        var directory = Path.Combine(Path.GetTempPath(), "cb-typed-script-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var (kind, mode) in new[] { ("Token", "Token"), ("UsernamePassword", "Credential") })
            {
                var fields = Fields(kind, true);
                var path = Path.Combine(directory, mode + ".ps1");
                var module = Path.Combine(AppContext.BaseDirectory, "CredBroker.psm1").Replace("'", "''");
                var script = $$"""
                    $ErrorActionPreference = 'Stop'
                    Import-Module '{{module}}'
                    function Get-Digest([string]$text) {
                        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text)))
                    }
                    if ('{{mode}}' -eq 'Token') {
                        $v = Get-CBToken
                        if ($v -isnot [Security.SecureString] -or
                            (Get-Digest ([Net.NetworkCredential]::new('', $v).Password)) -ne '{{Digest(fields.GetValueOrDefault("token", ""))}}') { throw 'Token mismatch.' }
                    } else {
                        $v = Get-CBCredential
                        if ($v -isnot [Management.Automation.PSCredential] -or
                            (Get-Digest $v.UserName) -ne '{{Digest(fields.GetValueOrDefault("username", ""))}}' -or
                            (Get-Digest ($v.GetNetworkCredential().Password)) -ne '{{Digest(fields.GetValueOrDefault("password", ""))}}') { throw 'Credential mismatch.' }
                    }
                    if ($env:CB_SCRIPT_MODE -or $env:CB_SCRIPT_TOKEN -or $env:CB_SCRIPT_USERNAME -or $env:CB_SCRIPT_PASSWORD) {
                        throw 'Script environment was not cleared.'
                    }
                    'verified'
                    """;
                await File.WriteAllTextAsync(path, script, new UTF8Encoding(false));
                var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path)));
                var resource = Resource(kind, "demo/typed", new ProcessProfileDefinition
                {
                    ScriptMode = mode, CredentialReference = "demo/typed",
                    Platforms = new Dictionary<string, ProcessLaunchDefinition>
                    {
                        ["default"] = new() { Executable = executable, FixedArguments = ["-NoProfile", "-NonInteractive", "-File", path], ScriptSha256 = hash }
                    }
                });
                var runtime = Runtime(resource);
                await runtime.PutCredentialAsync(new CredentialPutInput("demo/typed", kind, fields, "demo"));
                var result = await Execute(runtime, resource, manual: true);
                Require(result.State == ExecutionState.Completed && result.Stdout.Trim() == "verified",
                    $"Typed {kind} script delivery failed (state {result.State}, exit {result.ExitCode}).");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static ResourceDefinition Resource(string kind, string reference, ProcessProfileDefinition profile) => new()
    {
        Id = "demo/typed", DisplayName = "Typed test", CredentialKind = kind,
        Environment = BrokerEnvironment.Dev, AllowedOperations = ["process.run"],
        AllowedDeliveries = [DeliveryMode.ProcessEnv], ApprovalMode = ApprovalMode.Auto, ProcessProfile = profile
    };

    private static BrokerRuntime Runtime(ResourceDefinition resource) => new(
        new SingleResourceRegistry(resource), new DefaultPolicyEngine(), new MemorySecretStore(),
        new BasicProcessRunner(), new MemoryAuditSink());

    private static async Task<ExecutionRecordView> Execute(BrokerRuntime runtime, ResourceDefinition resource, bool manual)
    {
        var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));
        var request = await runtime.RequestAccessAsync("agent-a",
            new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 600, DeliveryMode.ProcessEnv));
        var grant = manual ? (await runtime.ApproveAsync(new ApproveRequestInput(request.RequestId))).Id : request.GrantId!;
        var run = await runtime.RunProcessAsync("agent-a", new ProcessRunInput(grant));
        var status = runtime.GetExecutionStatus("agent-a", new ExecutionStatusInput(run.ExecutionId));
        for (var i = 0; i < 1000 && status.State is ExecutionState.Starting or ExecutionState.Running; i++)
        {
            await Task.Delay(20);
            status = runtime.GetExecutionStatus("agent-a", new ExecutionStatusInput(run.ExecutionId));
        }
        return status;
    }

    private static async Task RejectInvalid()
    {
        const string reference = "demo/typed";
        var profile = new ProcessProfileDefinition { CredentialReference = reference };
        var resource = Resource("Token", reference, profile);
        var runtime = Runtime(resource);
        Task Put(string kind, Dictionary<string, string> fields, int? ttl = null) =>
            runtime.PutCredentialAsync(new CredentialPutInput(reference, kind, fields, "demo", ttl));
        foreach (var spec in CredentialCatalog.Kinds)
        {
            var fields = spec.Fields.Where(f => !f.Optional).ToDictionary(f => f.Name, _ => "synthetic");
            foreach (var key in fields.Keys)
                await ExpectError(() => Put(spec.Kind, fields.Where(pair => pair.Key != key).ToDictionary()), "invalid_credential");
        }
        foreach (var json in new[] { "null", "[]", "{}", "{", "{\"key\":1,\"key\":2}" })
            await ExpectError(() => Put("ServiceAccountJson", new() { ["json"] = json }), "invalid_credential");
        foreach (var invalid in new[] { "a\0b", new string('x', 24577) })
            await ExpectError(() => Put("Token", new() { ["token"] = invalid }), "invalid_credential");
        foreach (var ttl in new[] { -1, 0, 59, 2592001 })
            await ExpectError(() => Put("Token", new() { ["token"] = "value" }, ttl), "invalid_credential");
        await ExpectError(() => Put("Unknown", new()), "invalid_credential");
        await ExpectError(() => Put("Pem", new() { ["certificate"] = "not a certificate" }), "invalid_credential");
        await ExpectError(() => Put("Pfx", new() { ["pfxBase64"] = "AAAA" }), "invalid_credential");
        var pfx = Fields("Pfx", true);
        pfx["password"] = "wrong";
        await ExpectError(() => Put("Pfx", pfx), "invalid_credential");
        await ExpectError(() => Put("SshPrivateKey", new() { ["privateKey"] = "invalid" }), "invalid_credential");
        var ssh = Fields("SshPrivateKey", true);
        ssh["passphrase"] = "wrong";
        await ExpectError(() => Put("SshPrivateKey", ssh), "invalid_credential");
        await ExpectError(() => Put("Password", new() { ["password"] = "value" }), "credential_kind_mismatch");
        await ExpectError(() => runtime.PutSecretAsync(new SecretPutInput(reference, "value", "demo")), "credential_kind_mismatch");
        foreach (var invalid in new[] {
            profile with { ScriptMode = "Credential" },
            profile with { CredentialReference = "local/generated" },
            profile with { AllowedDynamicEnvironmentVariables = ["TOKEN"] },
            profile with { StaticSecretBindings = new Dictionary<string, string> { ["TOKEN"] = "other" } }
        })
            await ExpectError(() => {
                TypedCredentials.ValidateProfile(resource with { ProcessProfile = invalid });
                return Task.CompletedTask;
            }, "invalid_credential");
    }

    private static async Task ValidationAndRotation()
    {
        const string reference = "demo/typed";
        var resource = Resource("Token", reference, new ProcessProfileDefinition
        {
            CredentialReference = reference,
            Platforms = new Dictionary<string, ProcessLaunchDefinition> { ["default"] = new() { Executable = "unused" } }
        }) with { ApprovalMode = ApprovalMode.Manual };
        var store = new MemorySecretStore();
        var runtime = new BrokerRuntime(new SingleResourceRegistry(resource), new DefaultPolicyEngine(), store,
            new CaptureProcessRunner(), new MemoryAuditSink());
        await runtime.PutCredentialAsync(new CredentialPutInput(reference, "Token", new() { ["token"] = "synthetic-old" }, "demo"));
        foreach (var fields in new[]
        {
            new Dictionary<string, string>(),
            new Dictionary<string, string> { ["token"] = "" },
            new Dictionary<string, string> { ["token"] = "synthetic", ["unexpected"] = "synthetic" }
        })
            await ExpectError(() => runtime.PutCredentialAsync(new CredentialPutInput(reference, "Token", fields, "demo")), "invalid_credential");
        var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo", ConversationId: "conversation"),
            verifiedConversationId: "conversation");
        var input = new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 600, DeliveryMode.ProcessEnv, Reusable: true);
        var request = await runtime.RequestAccessAsync("agent-a", input);
        var consent = await runtime.ApproveAsync(new ApproveRequestInput(request.RequestId, Reusable: true));
        var pending = await runtime.RequestAccessAsync("agent-a", input);
        await runtime.PutCredentialAsync(new CredentialPutInput(reference, "Token", new() { ["token"] = "synthetic-new" }, "demo"));
        var grant = (GrantRecord)runtime.GetAccessStatus("agent-a", new AccessStatusInput(consent.Id));
        var cancelled = (AccessRequestRecord)runtime.GetAccessStatus("agent-a", new AccessStatusInput(pending.RequestId));
        Require(grant.State == GrantState.Revoked && cancelled.State == AccessRequestState.Cancelled, "Typed rotation did not invalidate prior access.");
    }

    private static async Task ExpectError(Func<Task> action, string code)
    {
        try { await action(); }
        catch (BrokerException ex) when (ex.Code == code) { return; }
        throw new InvalidOperationException($"Expected broker error {code}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
