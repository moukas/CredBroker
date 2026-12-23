using CredentialBroker.Contracts;
using CredentialBroker.Core;
using System.Text.Json;

namespace CredentialBroker.SmokeTests;

internal static class ApiChecks
{
    sealed class Provider : HttpMessageHandler
    {
        public int Reads, Issues;
        public bool Fail;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Method == HttpMethod.Post)
            {
                if (req.RequestUri!.AbsoluteUri != "https://issuer.invalid/token") throw new Exception();
                var body = await req.Content!.ReadAsStringAsync(ct);
                if (body.Contains("client_credentials") ? req.Headers.Authorization?.Scheme != "Basic" :
                    !body.Contains("refresh_token=" + (Issues == 0 ? "initial" : "rotated"))) throw new Exception();
                Issues++;
                return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(
                    """{"access_token":"issued","token_type":"Bearer","refresh_token":"rotated","expires_in":300}""") };
            }
            if (req.RequestUri!.AbsolutePath == "/rest/api/3/issue/ABC-1" && req.Headers.Authorization?.ToString() == "Bearer static")
                return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(
                    """{"id":"23","fields":{"status":{"statusCategory":{"key":"done"}}}}""") };
            if (req.RequestUri!.Host != "ci.invalid" || !req.RequestUri.Query.Contains("id:Demo") ||
                req.Headers.Authorization?.ToString() != "Bearer " + (Issues == 0 ? "static" : "issued")) throw new Exception();
            Reads++;
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(Fail ?
                """{"build":[{"id":12,"status":"sensitive"}]}""" :
                """{"build":[{"id":12,"status":"SUCCESS","extra":"sensitive"}]}""") };
        }
    }

    static async Task Denied(Func<Task> call, string code)
    {
        try { await call(); }
        catch (BrokerException e) when (e.Code == code) { return; }
        throw new Exception("Expected " + code);
    }

    public static async Task Run()
    {
        foreach (var kind in new[] { "Token", "OAuthClient", "OAuthTokens", "OAuthRefresh" })
        {
            var profile = new ResourceDefinition
            {
                Id = "demo/build", DisplayName = "Demo", Endpoint = "https://ci.invalid",
                Environment = BrokerEnvironment.Dev, CredentialKind = kind, ApprovalMode = ApprovalMode.Auto,
                AllowedClients = ["agent"], AllowedOperations = ["teamcity.builds.latest"],
                AllowedDeliveries = [DeliveryMode.ApiConnector], Api = new("demo/token", "Demo",
                    kind == "Token" ? null : "https://issuer.invalid/token", kind is "OAuthRefresh" or "OAuthTokens" ? "public" : null)
            };
            foreach (var invalid in new[] {
                profile with { Endpoint = "http://ci.invalid" },
                profile with { Endpoint = "https://ci.invalid/?override=true" },
                profile with { AllowedClients = [] },
                profile with { Api = profile.Api with { Target = "Demo,count:50" } },
                profile with { Api = profile.Api with { TokenEndpoint = "http://issuer.invalid" } }
            })
            {
                try { ApiProfiles.Validate(invalid); throw new Exception("Invalid connector accepted"); }
                catch (BrokerException e) when (e.Code == "invalid_connector") { }
            }
            var provider = new Provider();
            using var client = new HttpClient(provider);
            var store = new MemorySecretStore();
            var runtime = new BrokerRuntime(new SingleResourceRegistry(profile), new DefaultPolicyEngine(), store,
                new CaptureProcessRunner(), new MemoryAuditSink(), apiClient: client);
            await runtime.PutCredentialAsync(new("demo/token", kind, kind switch
            {
                "OAuthClient" => new() { ["clientId"] = "test", ["clientSecret"] = "private" },
                "OAuthRefresh" => new() { ["refreshToken"] = "initial" },
                "OAuthTokens" => new() { ["accessToken"] = "old", ["refreshToken"] = "initial" },
                _ => new() { ["token"] = "static" }
            }, "demo"));
            var session = await runtime.OpenSessionAsync("agent", new("demo"));
            var input = new AccessRequestInput(session.SessionId, profile.Id, profile.AllowedOperations, 60, DeliveryMode.ApiConnector);
            await Denied(() => runtime.RequestAccessAsync("agent", input), "access_denied");
            await Denied(() => runtime.RequestAccessAsync("agent", input with { Environment = BrokerEnvironment.Prod }), "access_denied");
            async Task<ApiExecuteInput> Grant() => new((await runtime.RequestAccessAsync("agent",
                input with { Environment = BrokerEnvironment.Dev })).GrantId!);
            var revoked = await Grant();
            await runtime.ReleaseGrantAsync("agent", new(revoked.GrantId));
            await Denied(() => runtime.ExecuteApiAsync("agent", revoked), "grant_inactive");
            var grant = await Grant();
            var result = await runtime.ExecuteApiAsync("agent", grant);
            if (result.Id != 12 || result.Status != "SUCCESS" || JsonSerializer.Serialize(result).Contains("sensitive"))
                throw new Exception("Invalid result");
            await Denied(() => runtime.ExecuteApiAsync("agent", grant), "grant_consumed");
            if (kind == "Token")
            {
                var jira = profile with { AllowedOperations = ["jira.issue.status"], Api = new("demo/token", "ABC-1") };
                await runtime.ReplaceRegistryAsync(new SingleResourceRegistry(jira), () => {}, default);
                var issue = await runtime.RequestAccessAsync("agent", input with { Environment = BrokerEnvironment.Dev,
                    Operations = jira.AllowedOperations });
                var category = await runtime.ExecuteApiAsync("agent", new(issue.GrantId!));
                if (category is not { Id: 23, Status: "done" }) throw new Exception("Jira status");
                await runtime.ReplaceRegistryAsync(new SingleResourceRegistry(profile), () => {}, default);
            }
            provider.Fail = true;
            var another = await Grant();
            await Denied(() => runtime.ExecuteApiAsync("agent", another), "connector_failed");
            if (provider.Reads != 2 || provider.Issues != (kind == "Token" ? 0 : 2)) throw new Exception("Unexpected traffic");
        }
    }
}
