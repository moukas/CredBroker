using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;
using System.Net;
using System.Security.Cryptography;

namespace CredentialBroker.SmokeTests;

internal static class RemoteChecks
{
    private static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    private sealed class Provider : HttpMessageHandler
    {
        public int Attempts;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            switch (req.RequestUri!.Host)
            {
                case "issuer.invalid":
                    Check(req.RequestUri.AbsolutePath == "/revoke" && req.Method == HttpMethod.Post &&
                        (await req.Content!.ReadAsStringAsync(ct)).Contains("token=synthetic-refresh"), "Incorrect revocation");
                    return new(++Attempts == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
                case "vault.invalid":
                    Check(req.Headers.GetValues("X-Vault-Token").Single() == "bootstrap" &&
                        req.RequestUri.AbsolutePath == "/v1/secret/data/project/read", "Incorrect Vault lookup");
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":{"data":{"token":"external-value"}}}""") };
                case "ci.invalid":
                    Check(req.Headers.Authorization?.ToString() == "Bearer external-value" &&
                        !req.Headers.Contains("X-Vault-Token"), "Incorrect external token");
                    return new(HttpStatusCode.OK) { Content = new StringContent("""{"build":[{"id":11,"status":"SUCCESS"}]}""") };
                default: throw new InvalidOperationException();
            }
        }
    }

    static ResourceDefinition Profile => new()
    {
        Id = "demo/build", DisplayName = "Demo", Endpoint = "https://ci.invalid",
        Environment = BrokerEnvironment.Dev, CredentialKind = "OAuthRefresh", ApprovalMode = ApprovalMode.Auto,
        AllowedClients = ["agent"], AllowedOperations = ["teamcity.builds.latest"],
        AllowedDeliveries = [DeliveryMode.ApiConnector], Api = new("demo/entry", "Demo",
            "https://issuer.invalid/token", "client", RevocationEndpoint:"https://issuer.invalid/revoke")
    };

    public static async Task Revocation()
    {
        var dir = Directory.CreateTempSubdirectory("cb-rev-");
        try
        {
            var handler = new Provider();
            using var http = new HttpClient(handler);
            var clock = new MutableTimeProvider();
            var verifier = new SecurityChecks.Verifier(() => true);
            BrokerRuntime Open(ResourceDefinition profile) => new(new SingleResourceRegistry(profile),
                new DefaultPolicyEngine(), new EncryptedFileSecretStore(dir.FullName, new TestKeyProtector()),
                new CaptureProcessRunner(), new MemoryAuditSink(), clock, identityVerifier:verifier, apiClient:http);
            var runtime = Open(Profile);
            await runtime.PutCredentialAsync(new("demo/entry","OAuthRefresh",new() { ["refreshToken"]="synthetic-refresh" }, "demo"));
            var item = (await runtime.VaultAsync(default)).Single();
            await runtime.ManageVaultAsync(new(item.Reference,item.Revision,"remote-revoke"),default);
            Check(verifier.Challenges.Count == 1, "Missing revocation authorization");
            await runtime.ProcessRevocationsAsync(default);
            item = (await runtime.VaultAsync(default)).Single();
            Check(item.Disabled && item.Revocation is { Attempts: 1, Completed: false }, "Not queued");
            await Open(Profile).ProcessRevocationsAsync(default);
            Check(handler.Attempts == 1, "Retry before deadline");
            clock.Current = clock.Current.AddMinutes(2);
            await Open(Profile with { Endpoint="https://other.invalid" }).ProcessRevocationsAsync(default);
            Check(handler.Attempts == 1, "Changed profile inherited authorization");
            runtime = Open(Profile);
            await runtime.ProcessRevocationsAsync(default);
            item = (await runtime.VaultAsync(default)).Single();
            Check(item.Disabled && item.Revocation is { Attempts: 2, Completed:true }, "No completion after restart");
            Check(!File.ReadAllText(Path.Combine(dir.FullName,"vault.json")).Contains("synthetic-refresh"), "Plaintext in queue");
        }
        finally { dir.Delete(true); }
    }

    public static async Task External()
    {
        var profile = Profile with { CredentialKind = "Token", Api = new("project/read", "Demo", ExternalSource:"ci") };
        var source = new ExternalSources(new() { ["ci"] = new("hashicorp-kv2", "demo/build", "https://ci.invalid",
            BrokerEnvironment.Dev, "agent", "teamcity.builds.latest", "Demo", "project/read", "https://vault.invalid/v1/secret/data") }, "bootstrap");
        using var http = new HttpClient(new Provider());
        var runtime = new BrokerRuntime(new SingleResourceRegistry(profile),new DefaultPolicyEngine(),new MemorySecretStore(),
            new CaptureProcessRunner(),new MemoryAuditSink(),apiClient:http,externalSources:source);
        var session = await runtime.OpenSessionAsync("agent",new("demo"));
        var request = new AccessRequestInput(session.SessionId,profile.Id,profile.AllowedOperations,60,
            DeliveryMode.ApiConnector,Environment:BrokerEnvironment.Dev);
        var grant = await runtime.RequestAccessAsync("agent",request);
        Check((await runtime.ExecuteApiAsync("agent",new(grant.GrantId!))).Id == 11,"Incorrect external response");
        var executable = Path.Combine(AppContext.BaseDirectory, "CredentialBroker.SmokeTests" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        var digest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(executable)));
        var cli = new ExternalSources(new() { ["ci"] = new("vaulter-cli", profile.Id, profile.Endpoint!,
            profile.Environment, "agent", profile.AllowedOperations.Single(), "Demo", "project/read",
            Executable: executable, Sha256: digest, Arguments: ["--external-fixture", "{reference}"]) });
        var local = new BrokerRuntime(new SingleResourceRegistry(profile), new DefaultPolicyEngine(), new MemorySecretStore(),
            new CaptureProcessRunner(), new MemoryAuditSink(), apiClient: http, externalSources: cli);
        var other = await local.OpenSessionAsync("agent", new("demo"));
        var localGrant = await local.RequestAccessAsync("agent", request with { SessionId = other.SessionId });
        Check((await local.ExecuteApiAsync("agent", new(localGrant.GrantId!))).Id == 11, "CLI source failed");
        await runtime.ReplaceRegistryAsync(new SingleResourceRegistry(profile with { Endpoint="https://other.invalid" }),()=>{},default);
        try { await runtime.RequestAccessAsync("agent",request); throw new Exception("External source retargeted"); }
        catch (BrokerException e) when (e.Code == "external_binding_denied") { }
    }

    public static async Task Ssh()
    {
        var r = Profile with { Api=null, Ssh=new("demo/key","agent","SHA256:"+new string('A',43),"hostname"),
            AllowedOperations=["ssh.exec"],AllowedDeliveries=[DeliveryMode.SshBroker],
            Endpoint="ssh://127.0.0.1:1",CredentialKind="SshPrivateKey" };
        var verifier = new SecurityChecks.Verifier(()=>true);
        var runtime = new BrokerRuntime(new SingleResourceRegistry(r),new DefaultPolicyEngine(),new MemorySecretStore(),
            new CaptureProcessRunner(),new MemoryAuditSink(),identityVerifier:verifier);
        using var rsa = RSA.Create(2048);
        await runtime.PutCredentialAsync(new("demo/key","SshPrivateKey",new(){["privateKey"]=rsa.ExportRSAPrivateKeyPem()},"demo"));
        var session = await runtime.OpenSessionAsync("agent",new("demo"));
        var req = await runtime.RequestAccessAsync("agent",new(session.SessionId,r.Id,r.AllowedOperations,60,
            DeliveryMode.SshBroker,Environment:BrokerEnvironment.Dev));
        Check(req.State==AccessRequestState.Pending,"SSH auto-approved");
        var grant = await runtime.ApproveAsync(new(req.RequestId));
        Check(verifier.Challenges.Single().Workload!.Contains("hostname"),"Missing command");
        foreach (var code in new[]{"ssh_failed","grant_consumed"})
        {
            try { await runtime.ExecuteSshAsync("agent",new(grant.Id)); throw new Exception("Unexpected SSH success"); }
            catch (BrokerException e) when (e.Code == code) { }
        }
    }

}
