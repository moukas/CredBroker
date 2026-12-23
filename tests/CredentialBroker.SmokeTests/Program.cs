using System.Net.Sockets;
using CredentialBroker.Infrastructure;
using CredentialBroker.BrokerHost;
using CredentialBroker.Transport;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.SmokeTests;

// Only used by the pinned external CLI adapter test. The value is synthetic.
if (args is ["--external-fixture", "project/read"])
{
    Console.WriteLine("external-value");
    return 0;
}

// tests/windows-agent.py passes only ephemeral fixture material through stdin.
if (args is ["--windows-agent", var hostFingerprint, var portText] && OperatingSystem.IsWindows())
{
    var pem = System.Text.Json.JsonSerializer.Deserialize<string>(Console.ReadLine()!)!;
    await AgentChecks.Exercise(pem, hostFingerprint, "demo", async socket =>
    {
        Console.WriteLine(socket);
        if (await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90)) != "done")
            throw new Exception("Windows clients did not finish");
    }, int.Parse(portText), minimumSignatures: 9);
    Console.WriteLine("PASS signature audit, revocation and expiry");
    return 0;
}

var tests = new List<(string Name, Func<Task> Run)>
{
    ("Durable remote revocation, retries and profile binding", RemoteChecks.Revocation),
    ("External KV read and destination binding", RemoteChecks.External),
    ("Shared SSH agent transport, permission checks and teardown", AgentChecks.Run),
    ("SSH authorization, failure and single-use policy", RemoteChecks.Ssh),
    ("Restricted OS process isolation", IsolationChecks.Isolation),
    ("API grants bind environment, consume once and protect OAuth material", ApiChecks.Run),
    ("Dev resource auto-grants", DevAutoGrant),
    ("UI language persists independently of credential metadata", () =>
    {
        var home = Directory.CreateTempSubdirectory("cb-lang-");
        try
        {
            UiLanguage.Initialize(home.FullName);
            var label = CredentialCatalog.Find("Password")!.Label;
            if (UiLanguage.Code != "cs" || UiLanguage.T(label) != "Heslo") throw new Exception("Default locale");
            UiLanguage.Save("en");
            UiLanguage.Initialize(home.FullName);
            if (UiLanguage.T(label) != "Password" || CredentialCatalog.Find("Password")!.Label != "Heslo")
                throw new Exception("Credential translation");
            try { UiLanguage.Save("de"); throw new Exception("Invalid locale accepted"); }
            catch (ArgumentOutOfRangeException) { }
            File.WriteAllText(Path.Combine(home.FullName, "ui-language.txt"), "bad");
            UiLanguage.Refresh();
            if (UiLanguage.Code != "cs") throw new Exception("Invalid locale fallback");
        }
        finally { home.Delete(true); }
        return Task.CompletedTask;
    }),
    ("Prod resource stays pending until admin approval", ProdRequiresApproval),
    ("Grant is bound to principal", PrincipalBinding),
    ("Codex delegates only fresh scopes, even for simultaneous identical thread IDs", CodexScopes),
    ("Paired clients require a token and retain peer binding", ClientPairing),
    ("Resource inventory requires a paired client", InventoryRequiresPairing),
    ("Conversation consent is isolated and revocable", ConversationConsentIsolation),
    ("Changed or deleted profiles cannot approve pending requests", StaleProfileApproval),
    ("Unverified sessions cannot obtain reusable consent", UnverifiedConsentDenied),
    ("Discovery and requests enforce client visibility", DiscoveryVisibility),
    ("Credential rotation revokes consent and pending requests", CredentialRotationInvalidates),
    ("Pinned PowerShell scripts receive typed credentials and reject changes", TrustedPowerShellScripts),
    ("Admin endpoint requires a separate token", AdminTokenAuthentication),
    ("Revoking a paired client invalidates its sessions and grants", RuntimeClientRevocation),
    ("Concurrent idempotent requests create only one grant", ConcurrentIdempotentRequest),
    ("Concurrent secret generation cannot overwrite a reference", ConcurrentSecretGeneration),
    ("Generated secret is injected by reference and output is redacted", SecretInjectionAndRedaction),
    ("Process grants are consumed atomically under concurrent use", ProcessGrantIsOneShot),
    ("Real child process receives and redacts a secret", RealProcessSecretDeliveryAndRedaction),
    ("Completed process does not leave detached descendants", CompletedProcessCleansDescendants),
    ("Revoking a grant stops a real child process", RevokingGrantStopsRealProcess),
    ("Expired production grant becomes unusable", GrantExpiry),
    ("Process profile resolves current platform or default", ProcessProfileResolution),
    ("Encrypted vault round-trip works through key-protector abstraction", VaultRoundTrip),
    ("Restart restores sessions and pending approvals but revokes old grants", PersistentStateRecovery),
    ("Local RPC round-trip works on the current OS transport", LocalRpcRoundTrip)
};

AccessChecks.Register(tests);
tests.Add(("TLS rejects substituted pins before RPC and supports parallel clients", TransportSecurityChecks.Run));
tests.Add(("Security policies, revisions, invalidation and identity", SecurityChecks.Run));
tests.Add(("Proposal password generation and literal dotenv selectors", ProposalChecks.Run));
tests.Add(("Vault lifecycle and revision checks", VaultChecks.Run));
tests.Add(("Create access safely in one operation", WizardChecks.Run));
StorageChecks.Register(tests);
ConcurrencyChecks.Register(tests);
TypedCredentialChecks.Register(tests);
if (args is ["--backup-only"] or ["--backup-only", _])
{
    tests.Clear();
    if (args.Length==2) BackupChecks.ExchangeDirectory=Path.GetFullPath(args[1]);
}
tests.Add(("Authorized backup and portable recovery", BackupChecks.Run));
var failed = 0;
foreach (var test in tests)
{
    try
    {
        await test.Run().WaitAsync(TimeSpan.FromSeconds(test.Run == BackupChecks.Run ? 180 : 60));
        Console.WriteLine($"PASS  {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"FAIL  {test.Name}");
        Console.WriteLine($"      {ex}");
    }
}

Console.WriteLine();
Console.WriteLine($"{tests.Count - failed}/{tests.Count} smoke tests passed.");
return failed == 0 ? 0 : 1;

static BrokerRuntime CreateRuntime(
    out MemorySecretStore secrets,
    out CaptureProcessRunner runner,
    out MutableTimeProvider time)
{
    secrets = new MemorySecretStore();
    runner = new CaptureProcessRunner();
    time = new MutableTimeProvider();
    return new BrokerRuntime(
        new FakeRegistry(),
        new DefaultPolicyEngine(),
        secrets,
        runner,
        new MemoryAuditSink(),
        time, identityVerifier: new SecurityChecks.Verifier(() => true));
}

static async Task DevAutoGrant()
{
    var runtime = CreateRuntime(out _, out _, out _);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));

    var result = await runtime.RequestAccessAsync(
        "agent-a",
        new AccessRequestInput(
            session.SessionId,
            "ghes/dev/project-a",
            [ "process.run" ],
            3600,
            DeliveryMode.ProcessEnv,
            "test"));

    Assert(result.State == AccessRequestState.Approved, "Dev request was not auto-approved.");
    Assert(!string.IsNullOrWhiteSpace(result.GrantId), "Dev request did not return a grant.");
}

static async Task ProdRequiresApproval()
{
    var runtime = CreateRuntime(out _, out _, out _);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));

    var result = await runtime.RequestAccessAsync(
        "agent-a",
        new AccessRequestInput(
            session.SessionId,
            "artifactory/prod/releases-reader",
            [ "artifact.read" ],
            900,
            DeliveryMode.ApiConnector,
            "inspect release"));

    Assert(result.State == AccessRequestState.Pending, "Prod request should be pending.");
    Assert(result.GrantId is null, "Pending prod request must not already contain a grant.");

    var pending = runtime.ListPendingRequests();
    Assert(pending.Any(p => p.RequestId == result.RequestId), "Prod request is not visible to approval plane.");

    var grant = await runtime.ApproveAsync(new ApproveRequestInput(result.RequestId, 600, "test-approver"));
    Assert(grant.State == GrantState.Active, "Approved prod grant is not active.");
}

static async Task PrincipalBinding()
{
    var runtime = CreateRuntime(out _, out _, out _);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));

    var result = await runtime.RequestAccessAsync(
        "agent-a",
        new AccessRequestInput(
            session.SessionId,
            "ghes/dev/project-a",
            [ "process.run" ],
            3600,
            DeliveryMode.ProcessEnv));

    try
    {
        _ = runtime.GetAccessStatus("agent-b", new AccessStatusInput(result.GrantId!));
        throw new Exception("A different principal was able to use the grant ID.");
    }
    catch (BrokerException ex) when (ex.Code == "principal_mismatch")
    {
    }
}

static async Task ConcurrentIdempotentRequest()
{
    var runtime = CreateRuntime(out _, out _, out _);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));
    var input = new AccessRequestInput(
        session.SessionId,
        "ghes/dev/project-a",
        ["process.run"],
        3600,
        DeliveryMode.ProcessEnv,
        "same request",
        "same-idempotency-key");

    var results = await Task.WhenAll(
        Task.Run(() => runtime.RequestAccessAsync("agent-a", input)),
        Task.Run(() => runtime.RequestAccessAsync("agent-a", input)));

    Assert(results[0].RequestId == results[1].RequestId, "Concurrent idempotent calls created different requests.");
    Assert(results[0].GrantId == results[1].GrantId, "Concurrent idempotent calls created different grants.");
}

static Task CodexScopes()
{
    var home = Directory.CreateTempSubdirectory("cb-codex-");
    try
    {
        const string admin = "linux:uid:1001|client:admin", host = "linux:uid:1001|client:codex";
        var store = new ClientPairingStore(home.FullName);
        var pairing = store.Pair(admin, new PairClientInput("codex", true));
        var other = store.Pair(admin, new PairClientInput("other"));
        var id = new CodexThreadInput(Guid.NewGuid().ToString("D"));
        static void Denied(string code, Action call)
        {
            try { call(); }
            catch (BrokerException e) when (e.Code == code) { return; }
            throw new Exception($"Expected {code}");
        }
        store = new ClientPairingStore(home.FullName);
        Denied("thread_required", () => store.Resolve(host, pairing.ClientToken));
        Denied("client_peer_mismatch", () => store.OpenCodexThread("linux:uid:1002|client:codex", pairing.ClientToken, id));
        Denied("client_auth_failed", () => store.OpenCodexThread(host, other.ClientToken, id));
        Denied("host_not_enabled", () => store.OpenCodexThread("linux:uid:1001|client:other", other.ClientToken, id));
        Denied("invalid_thread", () => store.OpenCodexThread(host, pairing.ClientToken, new("arbitrary-label")));
        var tokens = new string[32];
        Parallel.For(0, tokens.Length, i => tokens[i] = store.OpenCodexThread(host, pairing.ClientToken, id).ClientToken);
        var identities = tokens.Select(t => store.Resolve(host, t)).ToArray();
        Assert(identities.All(i => i.Conversation == id.ThreadId) && identities.Select(i => i.Principal).Distinct().Count() == tokens.Length,
            "An identical thread ID reused a scope");
        Denied("client_auth_failed", () => store.OpenCodexThread(host, tokens[0], id));
        Denied("client_auth_failed", () => new ClientPairingStore(home.FullName).Resolve(host, tokens[0]));
        store.Revoke(new RevokeClientInput("codex"));
        foreach (var token in tokens) Denied("client_not_paired", () => store.Resolve(host, token));
        return Task.CompletedTask;
    }
    finally { home.Delete(true); }
}

static Task ClientPairing()
{
    var dir = Path.Combine(Path.GetTempPath(), "cb-client-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new ClientPairingStore(dir);
        var paired = store.Pair("linux:uid:1001|client:pairing-admin", new PairClientInput("agent-a"));
        Assert(paired.ClientToken.Length >= 40, "Pairing token does not have sufficient entropy.");
        var persisted = File.ReadAllText(Path.Combine(dir, "clients", "registry.json"));
        Assert(!persisted.Contains(paired.ClientToken, StringComparison.Ordinal), "Pairing token was persisted in plaintext.");

        var clientPrincipal = "linux:uid:1001|client:agent-a";
        store.Authenticate(clientPrincipal, paired.ClientToken);

        try
        {
            store.Authenticate(clientPrincipal, "wrong-token");
            throw new Exception("Client pairing accepted an invalid token.");
        }
        catch (BrokerException ex) when (ex.Code == "client_auth_failed")
        {
        }

        try
        {
            store.Authenticate("linux:uid:2002|client:agent-a", paired.ClientToken);
            throw new Exception("Client pairing accepted a different OS peer.");
        }
        catch (BrokerException ex) when (ex.Code == "client_peer_mismatch")
        {
        }

        var reloaded = new ClientPairingStore(dir);
        reloaded.Authenticate(clientPrincipal, paired.ClientToken);
        reloaded.Revoke(new RevokeClientInput("agent-a"));

        try
        {
            reloaded.Authenticate(clientPrincipal, paired.ClientToken);
            throw new Exception("Revoked client remained authenticated.");
        }
        catch (BrokerException ex) when (ex.Code == "client_not_paired")
        {
        }
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    return Task.CompletedTask;
}

static async Task InventoryRequiresPairing()
{
    var dir = Path.Combine(Path.GetTempPath(), "cb-inventory-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var clients = new ClientPairingStore(dir);
        var endpoint = new LocalTransportEndpoint(LocalTransportKind.NamedPipe, "cb-inventory-test");
        var info = new BrokerHostInfo("test", "test", "test", "test", endpoint, endpoint);
        var dispatcher = new RpcDispatcher(CreateRuntime(out _, out _, out _), info, clients,
            new AdminTokenAuthenticator(new string('a', 64)));
        var payload = System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone();
        const string principal = "linux:uid:1001|client:agent-a";
        try
        {
            await dispatcher.HandlePublicAsync(new RpcRequest("1", "resources.list", principal, payload), CancellationToken.None);
            throw new Exception("Unpaired client received resource inventory.");
        }
        catch (BrokerException ex) when (ex.Code == "client_not_paired") { }

        var paired = clients.Pair("linux:uid:1001|client:admin", new PairClientInput("agent-a"));
        var result = await dispatcher.HandlePublicAsync(
            new RpcRequest("2", "resources.list", principal, payload, ClientToken: paired.ClientToken), CancellationToken.None);
        Assert(result is not null, "Paired inventory request returned no result.");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

static async Task ConversationConsentIsolation()
{
    var dir = Path.Combine(Path.GetTempPath(), "cb-conversation-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var clients = new ClientPairingStore(dir);
        const string adminPrincipal = "linux:uid:1001|client:admin";
        const string principal = "linux:uid:1001|client:agent-a";
        clients.Pair(adminPrincipal, new PairClientInput("agent-a"));
        var runtime = CreateRuntime(out _, out _, out _);
        var endpoint = new LocalTransportEndpoint(LocalTransportKind.NamedPipe, "cb-conversation-test");
        var info = new BrokerHostInfo("test", "test", "test", "test", endpoint, endpoint);
        var adminToken = new string('a', 64);
        var dispatcher = new RpcDispatcher(runtime, info, clients, new AdminTokenAuthenticator(adminToken));
        System.Text.Json.JsonElement Json<T>(T value) => System.Text.Json.JsonSerializer.SerializeToElement(value, BrokerJson.Options);
        async Task<T> Call<T>(string method, object payload, string token)
        {
            var result = await dispatcher.HandlePublicAsync(new RpcRequest("test", method, principal, Json(payload), token), CancellationToken.None);
            return (T)result!;
        }
        async Task<string> Bind(string conversation)
        {
            var result = await dispatcher.HandleAdminAsync(new RpcRequest("test", "admin.conversation.bind", adminPrincipal,
                Json(new { clientId = "agent-a", conversationId = conversation }), AdminToken: adminToken), CancellationToken.None);
            return ((PairClientOutput)result!).ClientToken;
        }
        async Task ExpectDenied(Func<Task> action, string operation)
        {
            try { await action(); }
            catch (BrokerException) { return; }
            throw new Exception($"Cross-conversation {operation} was accepted.");
        }

        var tokenA = await Bind("conversation-a");
        var tokenB = await Bind("conversation-b");
        var sessionA = await Call<OpenSessionOutput>("session.open", new OpenSessionInput("demo", ConversationId: "conversation-a"), tokenA);
        var sessionB = await Call<OpenSessionOutput>("session.open", new OpenSessionInput("demo", ConversationId: "conversation-b"), tokenB);
        Assert(sessionA.VerifiedConversation && sessionB.VerifiedConversation, "Bound sessions were not verified.");
        var request = await Call<AccessRequestOutput>("access.request",
            new AccessRequestInput(sessionA.SessionId, "ghes/dev/project-a", ["process.run"], 600, DeliveryMode.ProcessEnv, Reusable: true), tokenA);
        Assert(request.State == AccessRequestState.Pending, "Reusable consent must require approval.");
        var consent = await runtime.ApproveAsync(new ApproveRequestInput(request.RequestId, Reusable: true));
        Assert(consent.IsConsent, "Approval did not create reusable consent.");
        await ExpectDenied(async () => { await Call<object>("access.status", new AccessStatusInput(consent.Id), tokenB); }, "status");
        await ExpectDenied(async () => { await Call<object>("process.run", new ProcessRunInput("", ConsentId: consent.Id, ExecutionKey: "foreign"), tokenB); }, "execution");
        await ExpectDenied(async () => { await Call<object>("access.release", new ReleaseGrantInput(consent.Id), tokenB); }, "release");
        await ExpectDenied(async () => { await Call<object>("access.request", new AccessRequestInput(sessionA.SessionId, "ghes/dev/project-a", ["process.run"], 600, DeliveryMode.ProcessEnv), tokenB); }, "session use");
        var second = await Call<AccessRequestOutput>("access.request",
            new AccessRequestInput(sessionB.SessionId, "ghes/dev/project-a", ["process.run"], 600, DeliveryMode.ProcessEnv, Reusable: true), tokenB);
        Assert(second.State == AccessRequestState.Pending, "Second conversation reused consent.");
        var run1 = await Call<ProcessRunOutput>("process.run", new ProcessRunInput("", ConsentId: consent.Id, ExecutionKey: "run-1"), tokenA);
        var run2 = await Call<ProcessRunOutput>("process.run", new ProcessRunInput("", ConsentId: consent.Id, ExecutionKey: "run-2"), tokenA);
        Assert(run1.ExecutionId != run2.ExecutionId, "Repeated runs did not create distinct executions.");
        var retry = await Call<ProcessRunOutput>("process.run", new ProcessRunInput("", ConsentId: consent.Id, ExecutionKey: "run-1"), tokenA);
        Assert(retry.ExecutionId == run1.ExecutionId, "Execution retry duplicated the process.");
        await Call<object>("access.release", new ReleaseGrantInput(consent.Id), tokenA);
        await ExpectDenied(async () => { await Call<object>("process.run", new ProcessRunInput("", ConsentId: consent.Id, ExecutionKey: "after-release"), tokenA); }, "revoked execution");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

static async Task StaleProfileApproval()
{
    var original = new ResourceDefinition
    {
        Id = "demo/prod/read",
        DisplayName = "Production read",
        Environment = BrokerEnvironment.Prod,
        AllowedOperations = ["process.run"],
        AllowedDeliveries = [DeliveryMode.ProcessEnv],
        ApprovalMode = ApprovalMode.Manual,
        ProcessProfile = new ProcessProfileDefinition
        {
            Platforms = new Dictionary<string, ProcessLaunchDefinition>
            {
                ["default"] = new ProcessLaunchDefinition { Executable = "original" }
            }
        }
    };
    foreach (var replacement in new ResourceDefinition?[]
    {
        null,
        original with { Environment = BrokerEnvironment.Dev },
        original with { ProcessProfile = new ProcessProfileDefinition
        {
            Platforms = new Dictionary<string, ProcessLaunchDefinition>
            {
                ["default"] = new ProcessLaunchDefinition { Executable = "changed" }
            }
        }}
    })
    {
        var registry = new MutableResourceRegistry(original);
        var runtime = new BrokerRuntime(registry, new DefaultPolicyEngine(), new MemorySecretStore(),
            new CaptureProcessRunner(), new MemoryAuditSink(), new MutableTimeProvider());
        var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));
        var request = await runtime.RequestAccessAsync("agent-a",
            new AccessRequestInput(session.SessionId, original.Id, ["process.run"], 600, DeliveryMode.ProcessEnv));
        registry.Current = replacement;
        try
        {
            var grant = await runtime.ApproveAsync(new ApproveRequestInput(request.RequestId));
            Assert(grant.State != GrantState.Active, "Changed profile produced an active grant.");
        }
        catch (BrokerException) { }
    }
}

static async Task UnverifiedConsentDenied()
{
    var runtime = CreateRuntime(out _, out _, out _);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo", ConversationId: "caller-label"));
    Assert(!session.VerifiedConversation, "Caller-supplied conversation label was treated as verified.");
    try
    {
        var request = await runtime.RequestAccessAsync("agent-a",
            new AccessRequestInput(session.SessionId, "ghes/dev/project-a", ["process.run"], 600, DeliveryMode.ProcessEnv, Reusable: true));
        if (request.ConsentId is null && request.State != AccessRequestState.Pending)
            return; // A restricted one-shot fallback is acceptable.
        Assert(request.State == AccessRequestState.Pending, "Unverified session obtained reusable consent.");
        var grant = await runtime.ApproveAsync(new ApproveRequestInput(request.RequestId, Reusable: true));
        Assert(!grant.IsConsent, "Unverified session obtained reusable consent on approval.");
    }
    catch (BrokerException) { }
}

static async Task DiscoveryVisibility()
{
    var resource = new ResourceDefinition
    {
        Id = "private/read", DisplayName = "Private", Environment = BrokerEnvironment.Dev,
        AllowedOperations = ["process.run"], AllowedDeliveries = [DeliveryMode.ProcessEnv],
        ApprovalMode = ApprovalMode.Auto, AllowedClients = ["agent-a"]
    };
    var runtime = new BrokerRuntime(new SingleResourceRegistry(resource), new DefaultPolicyEngine(),
        new MemorySecretStore(), new CaptureProcessRunner(), new MemoryAuditSink());
    const string allowed = "linux:uid:1001|client:agent-a";
    const string denied = "linux:uid:1001|client:agent-b";
    Assert(runtime.ListResources(allowed).Count == 1, "Authorized client cannot discover its profile.");
    Assert(runtime.ListResources(denied).Count == 0, "Private profile appeared in another client's inventory.");
    var session = await runtime.OpenSessionAsync(denied, new OpenSessionInput("demo"));
    try
    {
        await runtime.RequestAccessAsync(denied,
            new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 600, DeliveryMode.ProcessEnv));
        throw new Exception("Unauthorized client requested a private profile.");
    }
    catch (BrokerException) { }
}

static async Task CredentialRotationInvalidates()
{
    const string reference = "demo/credential";
    const string principal = "agent-a";
    var resource = new ResourceDefinition
    {
        Id = "demo/prod/read", DisplayName = "Demo", Environment = BrokerEnvironment.Prod,
        AllowedOperations = ["process.run"], AllowedDeliveries = [DeliveryMode.ProcessEnv],
        ApprovalMode = ApprovalMode.Manual,
        ProcessProfile = new ProcessProfileDefinition
        {
            StaticSecretBindings = new Dictionary<string, string> { ["DEMO_SECRET"] = reference }
        }
    };
    var secrets = new MemorySecretStore();
    var runtime = new BrokerRuntime(new SingleResourceRegistry(resource), new DefaultPolicyEngine(),
        secrets, new CaptureProcessRunner(), new MemoryAuditSink(), new MutableTimeProvider(),
        security: new SecurityPreferences(Prod: ApprovalMode.Manual, AllowProdConversation: true));
    await runtime.PutSecretAsync(new SecretPutInput(reference, "synthetic-old", "demo"));
    var session = await runtime.OpenSessionAsync(principal, new OpenSessionInput("demo", ConversationId: "conversation"),
        verifiedConversationId: "conversation");
    var input = new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 600, DeliveryMode.ProcessEnv, Reusable: true);
    var first = await runtime.RequestAccessAsync(principal, input);
    var consent = await runtime.ApproveAsync(new ApproveRequestInput(first.RequestId, Reusable: true));
    var pending = await runtime.RequestAccessAsync(principal, input);
    var endpoint = new LocalTransportEndpoint(LocalTransportKind.NamedPipe, "cb-rotation-test");
    var info = new BrokerHostInfo("test", "test", "test", "test", endpoint, endpoint);
    var adminToken = new string('a', 64);
    var dispatcher = new RpcDispatcher(runtime, info, new ClientPairingStore(Path.GetTempPath()),
        new AdminTokenAuthenticator(adminToken));
    await dispatcher.HandleAdminAsync(new RpcRequest("rotate", "admin.secret.put", principal,
        BrokerJson.ToElement(new SecretPutInput(reference, "synthetic-new", "demo")), AdminToken: adminToken), CancellationToken.None);
    var revoked = (GrantRecord)runtime.GetAccessStatus(principal, new AccessStatusInput(consent.Id));
    var cancelled = (AccessRequestRecord)runtime.GetAccessStatus(principal, new AccessStatusInput(pending.RequestId));
    Assert(revoked.State == GrantState.Revoked, "Rotation left consent active.");
    Assert(cancelled.State == AccessRequestState.Cancelled, "Rotation left a pending request active.");
    Assert(secrets.GetPlaintext(reference) == "synthetic-new", "Rotation did not store the replacement.");
    try
    {
        await runtime.ApproveAsync(new ApproveRequestInput(pending.RequestId, Reusable: true));
        throw new Exception("Rotated pending request could still be approved.");
    }
    catch (BrokerException) { }
}

static async Task TrustedPowerShellScripts()
{
    var executableName = OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh";
    var executable = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Select(p => Path.Combine(p, executableName)).FirstOrDefault(File.Exists);
    if (executable is null)
    {
        throw new InvalidOperationException("This suite requires PowerShell 7 (pwsh on PATH).");
    }
    executable = Path.GetFullPath(executable);
    var dir = Path.Combine(Path.GetTempPath(), "cb-script-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var path = Path.Combine(dir, "approved.ps1");
        var module = Path.Combine(AppContext.BaseDirectory, "CredBroker.psm1").Replace("'", "''");
        static string Digest(string value) => Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
        var tokenHash = Digest("synthetic-demo-token");
        var userHash = Digest("synthetic-demo-user");
        var passwordHash = Digest("synthetic-demo-password");
        await File.WriteAllTextAsync(path, $$"""
            $ErrorActionPreference = 'Stop'
            Import-Module '{{module}}'
            if ($env:CB_SCRIPT_MODE -eq 'Token') { $value = Get-CBToken }
            elseif ($env:CB_SCRIPT_MODE -eq 'Credential') { $value = Get-CBCredential }
            else { throw 'Unexpected mode' }
            if ($env:CB_SCRIPT_MODE -or $env:CB_SCRIPT_PASSWORD -or $env:CB_SCRIPT_TOKEN -or $env:CB_SCRIPT_USERNAME) {
                throw 'Script environment was not cleared.'
            }
            function Get-Digest([string]$text) {
                [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text)))
            }
            if ($env:CB_SCRIPT_MODE) { throw 'Script mode was not cleared.' }
            if ($value -is [Security.SecureString]) {
                $plain = [Net.NetworkCredential]::new('', $value).Password
                if ((Get-Digest $plain) -ne '{{tokenHash}}') { throw 'Token value mismatch.' }
            } elseif ($value -is [Management.Automation.PSCredential]) {
                if ((Get-Digest $value.UserName) -ne '{{userHash}}' -or
                    (Get-Digest ($value.GetNetworkCredential().Password)) -ne '{{passwordHash}}') {
                    throw 'Credential value mismatch.'
                }
            } else { throw 'Unexpected credential type.' }
            $value.GetType().FullName
            """);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(path)));
        var secrets = new MemorySecretStore();
        foreach (var mode in new[] { "Token", "Credential" })
        {
            var bindings = mode == "Token"
                ? new Dictionary<string, string> { ["CB_SCRIPT_TOKEN"] = "demo/token" }
                : new Dictionary<string, string> { ["CB_SCRIPT_USERNAME"] = "demo/user", ["CB_SCRIPT_PASSWORD"] = "demo/password" };
            var resource = new ResourceDefinition
            {
                Id = "demo/" + mode, DisplayName = mode, Environment = BrokerEnvironment.Dev,
                AllowedOperations = ["process.run"], AllowedDeliveries = [DeliveryMode.ProcessEnv],
                ApprovalMode = ApprovalMode.Auto,
                ProcessProfile = new ProcessProfileDefinition
                {
                    ScriptMode = mode, StaticSecretBindings = bindings,
                    Platforms = new Dictionary<string, ProcessLaunchDefinition>
                    {
                        ["default"] = new ProcessLaunchDefinition
                        {
                            Executable = executable, FixedArguments = ["-NoProfile", "-NonInteractive", "-File", path],
                            ScriptSha256 = hash
                        }
                    }
                }
            };
            var runtime = new BrokerRuntime(new SingleResourceRegistry(resource), new DefaultPolicyEngine(),
                secrets, new BasicProcessRunner(), new MemoryAuditSink());
            foreach (var reference in bindings.Values)
                await runtime.PutSecretAsync(new SecretPutInput(reference, "synthetic-" + reference.Replace('/', '-'), "demo"));
            var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));
            var request = await runtime.RequestAccessAsync("agent-a",
                new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 600, DeliveryMode.ProcessEnv));
            Assert(request.State == AccessRequestState.Pending, "PowerShell delivery was auto-approved.");
            var grant = await runtime.ApproveAsync(new ApproveRequestInput(request.RequestId));
            var run = await runtime.RunProcessAsync("agent-a", new ProcessRunInput(grant.Id));
            var status = runtime.GetExecutionStatus("agent-a", new ExecutionStatusInput(run.ExecutionId));
            for (var i = 0; i < 1000 && status.State is ExecutionState.Starting or ExecutionState.Running; i++)
            {
                await Task.Delay(20);
                status = runtime.GetExecutionStatus("agent-a", new ExecutionStatusInput(run.ExecutionId));
            }
            var expected = mode == "Token" ? "System.Security.SecureString" : "System.Management.Automation.PSCredential";
            Assert(status.State == ExecutionState.Completed && status.Stdout.Trim() == expected,
                $"Unexpected {mode} result: {status.State} {status.Stdout} {status.Stderr}");
            var second = await runtime.RequestAccessAsync("agent-a",
                new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 600, DeliveryMode.ProcessEnv));
            var secondGrant = await runtime.ApproveAsync(new ApproveRequestInput(second.RequestId));
            await File.AppendAllTextAsync(path, "\nWrite-Output 'changed'\n");
            var changed = await runtime.RunProcessAsync("agent-a", new ProcessRunInput(secondGrant.Id));
            var changedStatus = runtime.GetExecutionStatus("agent-a", new ExecutionStatusInput(changed.ExecutionId));
            for (var i = 0; i < 1000 && changedStatus.State is ExecutionState.Starting or ExecutionState.Running; i++)
            {
                await Task.Delay(20);
                changedStatus = runtime.GetExecutionStatus("agent-a", new ExecutionStatusInput(changed.ExecutionId));
            }
            Assert(changedStatus.State == ExecutionState.Failed && !changedStatus.Stdout.Contains("changed", StringComparison.Ordinal),
                "Modified script was executed.");
            // Restore the exact bytes for the next mode.
            var modified = await File.ReadAllBytesAsync(path);
            await File.WriteAllBytesAsync(path, modified[..^System.Text.Encoding.UTF8.GetByteCount("\nWrite-Output 'changed'\n")]);
        }
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

static async Task AdminTokenAuthentication()
{
    var expected = new string('a', 64);
    var auth = new AdminTokenAuthenticator(expected);
    auth.Authenticate(expected);

    try
    {
        auth.Authenticate(new string('b', 64));
        throw new Exception("Admin authentication accepted the wrong token.");
    }
    catch (BrokerException ex) when (ex.Code == "admin_auth_failed")
    {
    }

    try
    {
        _ = new AdminTokenAuthenticator("too-short");
        throw new Exception("Admin authentication accepted a weak configured token.");
    }
    catch (InvalidOperationException)
    {
    }

    var dir = Path.Combine(Path.GetTempPath(), "cb-admin-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var endpoint = new LocalTransportEndpoint(LocalTransportKind.NamedPipe, "cb-admin-test");
        var info = new BrokerHostInfo("test", "test", "test", "test", endpoint, endpoint);
        var runtime = CreateRuntime(out _, out _, out _);
        var dispatcher = new RpcDispatcher(runtime, info, new ClientPairingStore(dir), auth);
        var payload = System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone();

        try
        {
            await dispatcher.HandleAdminAsync(new RpcRequest("1", "admin.health", "peer|client:test", payload), CancellationToken.None);
            throw new Exception("Admin RPC accepted a request without an admin token.");
        }
        catch (BrokerException ex) when (ex.Code == "admin_auth_failed")
        {
        }

        var result = await dispatcher.HandleAdminAsync(
            new RpcRequest("2", "admin.health", "peer|client:test", payload, AdminToken: expected),
            CancellationToken.None);
        Assert(result is not null, "Authenticated admin health request returned no result.");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

static async Task RuntimeClientRevocation()
{
    const string principal = "windows:sid:S-1-5-21-test|client:agent-a";
    var runtime = CreateRuntime(out _, out _, out _);
    var session = await runtime.OpenSessionAsync(principal, new OpenSessionInput("demo"));
    var access = await runtime.RequestAccessAsync(
        principal,
        new AccessRequestInput(session.SessionId, "ghes/dev/project-a", ["process.run"], 3600, DeliveryMode.ProcessEnv));

    await runtime.RevokeClientAsync(principal);
    var grant = (GrantRecord)runtime.GetAccessStatus(principal, new AccessStatusInput(access.GrantId!));
    Assert(grant.State == GrantState.Revoked, "Client revocation left an active grant.");

    try
    {
        await runtime.RequestAccessAsync(
            principal,
            new AccessRequestInput(session.SessionId, "ghes/dev/project-a", ["process.run"], 3600, DeliveryMode.ProcessEnv));
        throw new Exception("Client revocation left its session usable.");
    }
    catch (BrokerException ex) when (ex.Code == "session_not_found")
    {
    }
}

static async Task ConcurrentSecretGeneration()
{
    var runtime = CreateRuntime(out var secrets, out _, out _);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));
    var input = new SecretGenerateInput(session.SessionId, "run-concurrent", "same-name", 3600);

    async Task<string> Attempt()
    {
        try
        {
            var output = await runtime.GenerateSecretAsync("agent-a", input);
            return output.SecretReference;
        }
        catch (BrokerException ex) when (ex.Code == "secret_exists")
        {
            return "secret_exists";
        }
    }

    var results = await Task.WhenAll(Task.Run(Attempt), Task.Run(Attempt));
    Assert(results.Count(x => x != "secret_exists") == 1, "Concurrent secret generation did not produce exactly one winner.");
    Assert(results.Count(x => x == "secret_exists") == 1, "Colliding secret generation was not rejected.");
    var reference = results.Single(x => x != "secret_exists");
    Assert(!string.IsNullOrWhiteSpace(secrets.GetPlaintext(reference)), "Winning secret reference has no stored value.");
}

static async Task SecretInjectionAndRedaction()
{
    var runtime = CreateRuntime(out var secrets, out var runner, out _);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));

    var generated = await runtime.GenerateSecretAsync(
        "agent-a",
        new SecretGenerateInput(session.SessionId, "run-001", "db-password", 3600));

    var plaintext = secrets.GetPlaintext(generated.SecretReference);
    Assert(!generated.SecretReference.Contains(plaintext, StringComparison.Ordinal), "Secret reference contains plaintext.");

    var access = await runtime.RequestAccessAsync(
        "agent-a",
        new AccessRequestInput(
            session.SessionId,
            "local/demo/env-check",
            [ "process.run" ],
            3600,
            DeliveryMode.ProcessEnv));

    var execution = await runtime.RunProcessAsync(
        "agent-a",
        new ProcessRunInput(
            access.GrantId!,
            [],
            new Dictionary<string, string> { ["DEMO_SECRET"] = generated.SecretReference }));

    ExecutionRecordView status = runtime.GetExecutionStatus("agent-a", new ExecutionStatusInput(execution.ExecutionId));
    for (var i = 0; i < 100 && status.State is ExecutionState.Starting or ExecutionState.Running; i++)
    {
        await Task.Delay(10);
        status = runtime.GetExecutionStatus("agent-a", new ExecutionStatusInput(execution.ExecutionId));
    }

    Assert(runner.LastEnvironment is not null, "Runner did not receive an environment.");
    Assert(runner.LastEnvironment!["DEMO_SECRET"] == plaintext, "Runner did not receive the generated secret.");
    Assert(status.State == ExecutionState.Completed, "Execution did not complete.");
    Assert(!status.Stdout.Contains(plaintext, StringComparison.Ordinal), "Execution output leaked the plaintext secret.");
    Assert(status.Stdout.Contains("[REDACTED]", StringComparison.Ordinal), "Expected exact-value redaction did not happen.");
}

static async Task ProcessGrantIsOneShot()
{
    var runtime = CreateRuntime(out _, out _, out _);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo"));
    var access = await runtime.RequestAccessAsync(
        "agent-a",
        new AccessRequestInput(session.SessionId, "local/demo/env-check", ["process.run"], 3600, DeliveryMode.ProcessEnv));

    async Task<string> Attempt()
    {
        try
        {
            await runtime.RunProcessAsync("agent-a", new ProcessRunInput(access.GrantId!));
            return "accepted";
        }
        catch (BrokerException ex) when (ex.Code == "grant_consumed")
        {
            return "consumed";
        }
    }

    var outcomes = await Task.WhenAll(Task.Run(Attempt), Task.Run(Attempt));
    Assert(outcomes.Count(x => x == "accepted") == 1, "Concurrent calls did not result in exactly one accepted process run.");
    Assert(outcomes.Count(x => x == "consumed") == 1, "The losing concurrent call was not rejected as consumed.");
}

static async Task RealProcessSecretDeliveryAndRedaction()
{
    var secrets = new MemorySecretStore();
    var resource = new ResourceDefinition
    {
        Id = "local/demo/real-process",
        DisplayName = "Real process scenario",
        Environment = BrokerEnvironment.LocalTest,
        AllowedOperations = ["process.run"],
        AllowedDeliveries = [DeliveryMode.ProcessEnv],
        ApprovalMode = ApprovalMode.Auto,
        ProcessProfile = new ProcessProfileDefinition
        {
            Platforms = new Dictionary<string, ProcessLaunchDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                [OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux"] = OperatingSystem.IsWindows()
                    ? new ProcessLaunchDefinition
                    {
                        Executable = "powershell.exe",
                        FixedArguments = ["-NoProfile", "-NonInteractive", "-Command", "Write-Output $env:CB_SCENARIO_SECRET"]
                    }
                    : new ProcessLaunchDefinition
                    {
                        Executable = "/bin/sh",
                        FixedArguments = ["-c", "printf '%s' \"$CB_SCENARIO_SECRET\""]
                    }
            },
            AllowedDynamicEnvironmentVariables = ["CB_SCENARIO_SECRET"]
        }
    };

    var runtime = new BrokerRuntime(
        new SingleResourceRegistry(resource),
        new DefaultPolicyEngine(),
        secrets,
        new BasicProcessRunner(),
        new MemoryAuditSink());

    var session = await runtime.OpenSessionAsync("agent-real", new OpenSessionInput("demo"));
    var generated = await runtime.GenerateSecretAsync(
        "agent-real", new SecretGenerateInput(session.SessionId, "scenario-1", "secret", 3600));
    var plaintext = secrets.GetPlaintext(generated.SecretReference);
    var access = await runtime.RequestAccessAsync(
        "agent-real",
        new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 3600, DeliveryMode.ProcessEnv));
    var execution = await runtime.RunProcessAsync(
        "agent-real",
        new ProcessRunInput(access.GrantId!, SecretBindings: new Dictionary<string, string>
        {
            ["CB_SCENARIO_SECRET"] = generated.SecretReference
        }));

    ExecutionRecordView status = runtime.GetExecutionStatus("agent-real", new ExecutionStatusInput(execution.ExecutionId));
    for (var i = 0; i < 200 && status.State is ExecutionState.Starting or ExecutionState.Running; i++)
    {
        await Task.Delay(10);
        status = runtime.GetExecutionStatus("agent-real", new ExecutionStatusInput(execution.ExecutionId));
    }

    Assert(status.State == ExecutionState.Completed, $"Real process did not complete successfully: {status.State} {status.Stderr}");
    Assert(!status.Stdout.Contains(plaintext, StringComparison.Ordinal), "Real process output exposed the secret.");
    Assert(status.Stdout.Contains("[REDACTED]", StringComparison.Ordinal), "Real process output was not redacted.");
}

static async Task RevokingGrantStopsRealProcess()
{
    var sentinel = Path.Combine(Path.GetTempPath(), "cb-child-survived-" + Guid.NewGuid().ToString("N"));
    var startedMarker = Path.Combine(Path.GetTempPath(), "cb-child-started-" + Guid.NewGuid().ToString("N"));
    var quotedSentinel = sentinel.Replace("'", "''", StringComparison.Ordinal);
    var quotedStartedMarker = startedMarker.Replace("'", "''", StringComparison.Ordinal);
    var launch = OperatingSystem.IsWindows()
        ? new ProcessLaunchDefinition
        {
            Executable = "powershell.exe",
            FixedArguments =
            [
                "-NoProfile", "-NonInteractive", "-Command",
                $"$child = Start-Process -WindowStyle Hidden -FilePath 'cmd.exe' -PassThru -ArgumentList @('/c', 'timeout /t 2 /nobreak >nul & echo escaped > \"{quotedSentinel}\"'); Set-Content -LiteralPath '{quotedStartedMarker}' -Value $child.Id; Start-Sleep -Seconds 60"
            ]
        }
        : new ProcessLaunchDefinition
        {
            Executable = "/bin/sh",
            FixedArguments = ["-c", $"(sleep 2; echo escaped > '{quotedSentinel}') & echo started > '{quotedStartedMarker}'; sleep 60"]
        };
    var resource = new ResourceDefinition
    {
        Id = "local/demo/long-process",
        DisplayName = "Long running process scenario",
        Environment = BrokerEnvironment.LocalTest,
        AllowedOperations = ["process.run"],
        AllowedDeliveries = [DeliveryMode.ProcessEnv],
        ApprovalMode = ApprovalMode.Auto,
        ProcessProfile = new ProcessProfileDefinition
        {
            Platforms = new Dictionary<string, ProcessLaunchDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                [OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux"] = launch
            }
        }
    };
    var runtime = new BrokerRuntime(
        new SingleResourceRegistry(resource),
        new DefaultPolicyEngine(),
        new MemorySecretStore(),
        new BasicProcessRunner(),
        new MemoryAuditSink());
    var session = await runtime.OpenSessionAsync("agent-stop", new OpenSessionInput("demo"));
    var access = await runtime.RequestAccessAsync(
        "agent-stop",
        new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 3600, DeliveryMode.ProcessEnv));
    var execution = await runtime.RunProcessAsync("agent-stop", new ProcessRunInput(access.GrantId!));

    ExecutionRecordView status = runtime.GetExecutionStatus("agent-stop", new ExecutionStatusInput(execution.ExecutionId));
    for (var i = 0; i < 1000 && status.State is ExecutionState.Starting; i++)
    {
        await Task.Delay(10);
        status = runtime.GetExecutionStatus("agent-stop", new ExecutionStatusInput(execution.ExecutionId));
    }
    Assert(status.State == ExecutionState.Running, $"Long-running process never entered Running: {status.State} {status.Stderr}");

    for (var i = 0; i < 100 && !File.Exists(startedMarker); i++)
        await Task.Delay(20);
    Assert(File.Exists(startedMarker), "The long-running process did not start its descendant before revoke.");
    await runtime.ReleaseGrantAsync("agent-stop", new ReleaseGrantInput(access.GrantId!));
    for (var i = 0; i < 1000 && status.State is ExecutionState.Starting or ExecutionState.Running; i++)
    {
        await Task.Delay(10);
        status = runtime.GetExecutionStatus("agent-stop", new ExecutionStatusInput(execution.ExecutionId));
    }
    Assert(status.State == ExecutionState.Cancelled, $"Revoked grant did not stop the process: {status.State}");
    await Task.Delay(2500);
    Assert(!File.Exists(sentinel), "A descendant process escaped the broker's process containment.");
    try { File.Delete(sentinel); } catch { }
    try { File.Delete(startedMarker); } catch { }
}

static async Task GrantExpiry()
{
    var runtime = CreateRuntime(out _, out _, out var time);
    var session = await runtime.OpenSessionAsync("agent-a", new OpenSessionInput("demo", 3600));

    var request = await runtime.RequestAccessAsync(
        "agent-a",
        new AccessRequestInput(
            session.SessionId,
            "artifactory/prod/releases-reader",
            [ "artifact.read" ],
            900,
            DeliveryMode.ApiConnector));

    var grant = await runtime.ApproveAsync(new ApproveRequestInput(request.RequestId, 30, "test-approver"));
    time.Current = time.Current.AddSeconds(31);
    await runtime.SweepExpiredAsync();

    var status = runtime.GetAccessStatus("agent-a", new AccessStatusInput(grant.Id));
    var typed = (GrantRecord)status;
    Assert(typed.State == GrantState.Expired, "Expired grant was not marked expired.");
}

static async Task CompletedProcessCleansDescendants()
{
    var sentinel = Path.Combine(Path.GetTempPath(), "cb-completed-child-" + Guid.NewGuid().ToString("N"));
    var quotedSentinel = sentinel.Replace("'", "''", StringComparison.Ordinal);
    var launch = OperatingSystem.IsWindows()
        ? new ProcessLaunchDefinition
        {
            Executable = "powershell.exe",
            FixedArguments =
            [
                "-NoProfile", "-NonInteractive", "-Command",
                $"Start-Process -WindowStyle Hidden -FilePath 'cmd.exe' -ArgumentList @('/c', 'timeout /t 2 /nobreak >nul & echo escaped > \"{quotedSentinel}\"'); Write-Output 'parent done'"
            ]
        }
        : new ProcessLaunchDefinition
        {
            Executable = "/bin/sh",
            FixedArguments = ["-c", $"(sleep 2; echo escaped > '{quotedSentinel}') & echo parent done"]
        };
    var resource = new ResourceDefinition
    {
        Id = "local/demo/short-process",
        DisplayName = "Short process with detached descendant",
        Environment = BrokerEnvironment.LocalTest,
        AllowedOperations = ["process.run"],
        AllowedDeliveries = [DeliveryMode.ProcessEnv],
        ApprovalMode = ApprovalMode.Auto,
        ProcessProfile = new ProcessProfileDefinition
        {
            Platforms = new Dictionary<string, ProcessLaunchDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                [OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux"] = launch
            }
        }
    };
    var runtime = new BrokerRuntime(
        new SingleResourceRegistry(resource),
        new DefaultPolicyEngine(),
        new MemorySecretStore(),
        new BasicProcessRunner(),
        new MemoryAuditSink());
    var session = await runtime.OpenSessionAsync("agent-complete", new OpenSessionInput("demo"));
    var access = await runtime.RequestAccessAsync(
        "agent-complete",
        new AccessRequestInput(session.SessionId, resource.Id, ["process.run"], 3600, DeliveryMode.ProcessEnv));
    var execution = await runtime.RunProcessAsync("agent-complete", new ProcessRunInput(access.GrantId!));

    ExecutionRecordView status = runtime.GetExecutionStatus("agent-complete", new ExecutionStatusInput(execution.ExecutionId));
    for (var i = 0; i < 500 && status.State is ExecutionState.Starting or ExecutionState.Running; i++)
    {
        await Task.Delay(10);
        status = runtime.GetExecutionStatus("agent-complete", new ExecutionStatusInput(execution.ExecutionId));
    }
    Assert(status.State == ExecutionState.Completed, $"Short parent process did not complete: {status.State} {status.Stderr}");
    Assert(status.Stdout.Contains("parent done", StringComparison.Ordinal), "Parent process output was not captured.");

    await Task.Delay(2500);
    Assert(!File.Exists(sentinel), "A descendant continued running after the registered parent process completed.");
    try { File.Delete(sentinel); } catch { }
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

static Task ProcessProfileResolution()
{
    var profile = new ProcessProfileDefinition
    {
        Platforms = new Dictionary<string, ProcessLaunchDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["default"] = new ProcessLaunchDefinition { Executable = "portable-default" },
            ["windows"] = new ProcessLaunchDefinition { Executable = "windows-tool" },
            ["linux"] = new ProcessLaunchDefinition { Executable = "linux-tool" },
            ["macos"] = new ProcessLaunchDefinition { Executable = "macos-tool" }
        }
    };

    var launch = ProcessProfileResolver.Resolve(profile);
    var expected = OperatingSystem.IsWindows() ? "windows-tool"
        : OperatingSystem.IsLinux() ? "linux-tool"
        : OperatingSystem.IsMacOS() ? "macos-tool"
        : "portable-default";
    Assert(launch.Executable == expected, $"Expected '{expected}', got '{launch.Executable}'.");
    return Task.CompletedTask;
}


static async Task VaultRoundTrip()
{
    var dir = Path.Combine(Path.GetTempPath(), "cb-vault-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new EncryptedFileSecretStore(dir, new TestKeyProtector());
        var now = DateTimeOffset.UtcNow;
        var metadata = new SecretMetadata("local/test/run/value", "test", "run", now, now.AddMinutes(5), "test");
        await store.PutAsync(metadata, "super-secret-value");

        var reloaded = new EncryptedFileSecretStore(dir, new TestKeyProtector());
        var value = await reloaded.ResolveAsync(metadata.Reference);
        Assert(value == "super-secret-value", "Vault did not decrypt the persisted secret.");

        var raw = await File.ReadAllTextAsync(Path.Combine(dir, "vault.json"));
        Assert(!raw.Contains("super-secret-value", StringComparison.Ordinal), "Vault persisted plaintext secret material.");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

static async Task PersistentStateRecovery()
{
    var dir = Path.Combine(Path.GetTempPath(), "cb-state-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var stateStore = new JsonBrokerStateStore(dir);
        var firstRuntime = new BrokerRuntime(
            new FakeRegistry(),
            new DefaultPolicyEngine(),
            new MemorySecretStore(),
            new CaptureProcessRunner(),
            new MemoryAuditSink(),
            stateStore: stateStore);

        var session = await firstRuntime.OpenSessionAsync("agent-restart", new OpenSessionInput("demo"));
        var pending = await firstRuntime.RequestAccessAsync(
            "agent-restart",
            new AccessRequestInput(
                session.SessionId,
                "artifactory/prod/releases-reader",
                ["artifact.read"],
                900,
                DeliveryMode.ApiConnector,
                "sensitive free text reason",
                "sensitive-idempotency-key"));
        var granted = await firstRuntime.RequestAccessAsync(
            "agent-restart",
            new AccessRequestInput(session.SessionId, "ghes/dev/project-a", ["process.run"], 600, DeliveryMode.ProcessEnv));

        var rawState = await File.ReadAllTextAsync(Path.Combine(dir, "state", "broker-state.json"));
        Assert(!rawState.Contains("sensitive free text reason", StringComparison.Ordinal), "Persistent state stored a request reason.");
        Assert(!rawState.Contains("sensitive-idempotency-key", StringComparison.Ordinal), "Persistent state stored a raw idempotency key.");

        var restarted = new BrokerRuntime(
            new FakeRegistry(),
            new DefaultPolicyEngine(),
            new MemorySecretStore(),
            new CaptureProcessRunner(),
            new MemoryAuditSink(),
            stateStore: new JsonBrokerStateStore(dir), identityVerifier: new SecurityChecks.Verifier(() => true));

        Assert(restarted.ListPendingRequests().Any(x => x.RequestId == pending.RequestId), "Pending approval was lost after restart.");
        var replay = await restarted.RequestAccessAsync(
            "agent-restart",
            new AccessRequestInput(
                session.SessionId,
                "artifactory/prod/releases-reader",
                ["artifact.read"],
                900,
                DeliveryMode.ApiConnector,
                "sensitive free text reason",
                "sensitive-idempotency-key"));
        Assert(replay.RequestId == pending.RequestId, "Idempotency replay created a second request after restart.");

        try
        {
            _ = restarted.GetAccessStatus("agent-restart", new AccessStatusInput(granted.GrantId!));
            throw new Exception("A pre-restart grant was restored.");
        }
        catch (BrokerException ex) when (ex.Code == "not_found")
        {
        }

        var oldRequest = (AccessRequestRecord)restarted.GetAccessStatus("agent-restart", new AccessStatusInput(granted.RequestId));
        Assert(oldRequest.State == AccessRequestState.Cancelled, "Pre-restart approved request did not fail closed.");
        var approved = await restarted.ApproveAsync(new ApproveRequestInput(pending.RequestId, 600, "restart-approver"));
        Assert(approved.State == GrantState.Active, "Restored pending request could not be approved.");
    }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

static async Task LocalRpcRoundTrip()
{
    var id = Guid.NewGuid().ToString("N");
    var socketDir = Path.Combine(Path.GetTempPath(), "cb-rpc-test-" + id);
    var pairingDir = Path.Combine(Path.GetTempPath(), "cb-rpc-pairing-test-" + id);
    var pairing = new ClientPairingStore(pairingDir);
    if (!OperatingSystem.IsWindows())
        Directory.CreateDirectory(socketDir);
    var endpoint = OperatingSystem.IsWindows()
        ? new LocalTransportEndpoint(LocalTransportKind.NamedPipe, "cb-test-" + id)
        : new LocalTransportEndpoint(LocalTransportKind.UnixDomainSocket, Path.Combine(socketDir, "rpc.sock"));

    using var cts = new CancellationTokenSource();
    var server = new LocalRpcServer(endpoint, (request, _) =>
    {
        if (request.Method == "identity")
            return Task.FromResult<object?>(new { principal = request.PrincipalId });
        pairing.Authenticate(request.PrincipalId, request.ClientToken);
        return Task.FromResult<object?>(new { method = request.Method, principal = request.PrincipalId });
    });

    var serverTask = server.RunAsync(cts.Token);
    try
    {
        await Task.Delay(50);
        var pairingAdmin = new LocalRpcClient(endpoint, "pairing-admin");
        var identity = await pairingAdmin.CallAsync<System.Text.Json.JsonElement>("identity");
        var pairResult = pairing.Pair(
            identity.GetProperty("principal").GetString()!,
            new PairClientInput("transport-test"));

        var client = new LocalRpcClient(endpoint, "transport-test", pairResult.ClientToken);
        var result = await client.CallAsync<System.Text.Json.JsonElement>("ping");
        Assert(result.GetProperty("method").GetString() == "ping", "RPC method did not round-trip.");
        var principal = result.GetProperty("principal").GetString() ?? "";
        Assert(principal.EndsWith("|client:transport-test", StringComparison.Ordinal), "RPC principal was not bound to the OS peer identity.");
        if (OperatingSystem.IsWindows())
            Assert(principal.Contains("windows:sid:S-1-", StringComparison.Ordinal), "Windows RPC identity was not normalized to a SID.");
        if (OperatingSystem.IsLinux())
            Assert(principal.Contains("linux:uid:", StringComparison.Ordinal), "Linux RPC identity was not bound to the peer UID.");

        try
        {
            await new LocalRpcClient(endpoint, "transport-test", "invalid-token")
                .CallAsync<System.Text.Json.JsonElement>("ping");
            throw new Exception("Local RPC accepted a paired client with an invalid token.");
        }
        catch (RpcCallException ex) when (ex.Code == "client_auth_failed")
        {
        }

        try
        {
            await new LocalRpcClient(endpoint, "unpaired-client")
                .CallAsync<System.Text.Json.JsonElement>("ping");
            throw new Exception("Local RPC accepted an unpaired client.");
        }
        catch (RpcCallException ex) when (ex.Code == "client_not_paired")
        {
        }
    }
    finally
    {
        cts.Cancel();
        try { await serverTask; } catch (OperationCanceledException) { }
        catch (SocketException) when (cts.IsCancellationRequested) { }
        if (!OperatingSystem.IsWindows())
        {
            try { Directory.Delete(socketDir, recursive: true); } catch { }
        }
        try { Directory.Delete(pairingDir, recursive: true); } catch { }
    }
}

