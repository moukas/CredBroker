using CredentialBroker.Contracts;
using CredentialBroker.BrokerHost;
using CredentialBroker.Infrastructure;
using CredentialBroker.Transport;
using CredentialBroker.Core;

namespace CredentialBroker.SmokeTests;

internal static class SecurityChecks
{
    const string Principal = "peer|client:agent|scope:one";
    const string Id = "local/demo/env-check";
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal sealed class Verifier(Func<bool> result) : IIdentityVerifier
    {
        public readonly List<IdentityChallenge> Challenges = [];
        public Task<bool> VerifyAsync(IdentityChallenge challenge, CancellationToken ct)
        {
            Challenges.Add(challenge);
            return Task.FromResult(result());
        }
    }

    static BrokerRuntime Create(IIdentityVerifier? verifier, ApprovalMode mode = ApprovalMode.Auto) => new(
        new SingleResourceRegistry(new FakeRegistry().Find(Id)! with { ApprovalMode = mode }),
        new DefaultPolicyEngine(), new MemorySecretStore(), new CaptureProcessRunner(), new MemoryAuditSink(),
        identityVerifier: verifier);

    static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (BrokerException) { return; }
        throw new InvalidOperationException("Security change unexpectedly succeeded.");
    }

    private static async Task CheckAdminPolicies()
    {
        var dir = Directory.CreateTempSubdirectory("cb-admin-verify-");
        try
        {
            var allowed = true;
            var verifier = new Verifier(() => allowed);
            var runtime = Create(verifier);
            await runtime.SetSecurityAsync(runtime.Security with { VerifyEdits=true, VerifyPairing=true, VerifyOpen=true }, _ => {},default);
            var endpoint = new LocalTransportEndpoint(LocalTransportKind.NamedPipe, "test");
            var info = new BrokerHostInfo("test","test","test","test",endpoint,endpoint);
            string token = new string('t',64);
            var clients = new ClientPairingStore(dir.FullName);
            var dispatcher = new RpcDispatcher(runtime,info,clients,new AdminTokenAuthenticator(token));
            Task<object?> Invoke(string method, object arg) => dispatcher.HandleAdminAsync(
                new RpcRequest("test",method,Principal,BrokerJson.ToElement(arg),AdminToken:token), default);
            allowed = false;
            await Reject(() => Invoke("admin.security.unlock",new {}));
            await Reject(() => Invoke("admin.security.test",new {}));
            await Reject(() => Invoke("admin.client.pair",new PairClientInput("fixture")));
            await Reject(() => Invoke("admin.conversation.bind",new BindConversationInput("fixture","chat")));
            await Reject(() => runtime.PutSecretAsync(new SecretPutInput("test/ref","synthetic","test")));
            Check(clients.List().Length == 0 && verifier.Challenges.Count == 6, "An admin action bypassed or ignored verification.");
            allowed = true;
            await Invoke("admin.client.pair",new PairClientInput("fixture"));
            Check(clients.List().Length == 1, "Verified pairing failed.");
        }
        finally { dir.Delete(true); }
    }

    public static async Task Run()
    {
        var directory = Directory.CreateTempSubdirectory("cb-security-");
        try
        {
            var file = new SecurityFile(directory.FullName);
            var expected = file.Load() with { Revision = "first", VerifyPairing=true, VerifyEdits=true, VerifyOpen=true,
                Dev=ApprovalMode.Identity, AllowProdConversation=false, IdleMinutes=5 };
            file.Save(expected);
            Check(new SecurityFile(directory.FullName).Load() == expected, "Security preferences lost on restart.");
            File.WriteAllText(Path.Combine(directory.FullName, "security.json"), "{}");
            try { file.Load(); throw new InvalidOperationException("Partial preferences loaded."); }
            catch (InvalidDataException) { }
        }
        finally { directory.Delete(true); }
        await CheckAdminPolicies();
        var verifier = new Verifier(() => true);
        var runtime = Create(verifier);
        var defaults = runtime.Security;
        Check(defaults.Dev == ApprovalMode.Auto && defaults.Prod == ApprovalMode.Identity &&
            defaults.ProdAdmin == ApprovalMode.Identity && !defaults.AllowProdConversation, "Unexpected security defaults.");

        var session = await runtime.OpenSessionAsync(Principal, new("demo"), verifiedConversationId: "one");
        var request = await runtime.RequestAccessAsync(Principal,
            new(session.SessionId, Id, ["process.run"], 600, DeliveryMode.ProcessEnv));
        Check(request.GrantId != null, "Automatic access was not granted.");
        var next = defaults with { LocalTest = ApprovalMode.Identity };
        int commits = 0;
        await runtime.SetSecurityAsync(next, _ => commits++, default);
        Check(commits == 1 && verifier.Challenges.Count == 1, "Save must verify identity and commit once.");
        Check(runtime.Security.Revision != defaults.Revision, "Security revision did not change.");
        Check(runtime.ListResources().Single().ApprovalMode == ApprovalMode.Identity, "New policy was not applied.");
        Check(runtime.Inventory().Grants.All(g => g.Id != request.GrantId), "Previous grant survived stricter policy.");
        var fresh = await runtime.RequestAccessAsync(Principal,
            new(session.SessionId, Id, ["process.run"], 600, DeliveryMode.ProcessEnv));
        Check(fresh.State == AccessRequestState.Pending && fresh.GrantId == null, "Identity policy was bypassed.");

        await Reject(() => runtime.SetSecurityAsync(defaults, _ => commits++, default));
        Check(commits == 1, "Stale revision committed.");

        var denied = Create(new Verifier(() => false));
        var original = denied.Security;
        await Reject(() => denied.SetSecurityAsync(original with { LocalTest = ApprovalMode.Identity }, _ => commits++, default));
        Check(denied.Security == original && commits == 1, "Denied save changed policy.");
        var unavailable = Create(null);
        await Reject(() => unavailable.SetSecurityAsync(unavailable.Security, _ => commits++, default));
        Check(commits == 1, "Missing verifier allowed a save.");

        var invalid = Create(new Verifier(() => true));
        var before = invalid.Security;
        await Reject(() => invalid.SetSecurityAsync(before with { Dev = (ApprovalMode)999 }, _ => commits++, default));
        Check(invalid.Security == before && commits == 1, "Invalid mode was saved.");

        var strict = Create(new Verifier(() => true), ApprovalMode.Identity);
        await strict.SetSecurityAsync(strict.Security with { LocalTest = ApprovalMode.Auto }, _ => {}, default);
        Check(strict.ListResources().Single().ApprovalMode == ApprovalMode.Identity, "Policy downgraded a profile.");

        var prodResource = new FakeRegistry().Find(Id)! with { Environment = BrokerEnvironment.Prod, ApprovalMode = ApprovalMode.Auto };
        var prod = new BrokerRuntime(new SingleResourceRegistry(prodResource), new DefaultPolicyEngine(),
            new MemorySecretStore(), new CaptureProcessRunner(), new MemoryAuditSink(), identityVerifier: new Verifier(() => true));
        await prod.SetSecurityAsync(prod.Security with { AllowProdConversation = false }, _ => {}, default);
        var prodSession = await prod.OpenSessionAsync(Principal, new("demo"), verifiedConversationId: "one");
        await Reject(() => prod.RequestAccessAsync(Principal, new(prodSession.SessionId, Id,
            ["process.run"], 600, DeliveryMode.ProcessEnv, Reusable: true)));
        var single = await prod.RequestAccessAsync(Principal, new(prodSession.SessionId, Id,
            ["process.run"], 600, DeliveryMode.ProcessEnv));
        Check(single.State == AccessRequestState.Pending, "Production single-use approval was bypassed.");
    }
}
