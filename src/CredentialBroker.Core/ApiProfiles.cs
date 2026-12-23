using CredentialBroker.Contracts;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CredentialBroker.Core;

public static class ApiProfiles
{
    private static bool Https(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var u) && u.Scheme == "https" &&
        u.UserInfo == "" && u.Query == "" && u.Fragment == "" && !address.Any(char.IsControl);

    internal static string Summary(ResourceDefinition r) =>
        $"{r.Api!.Target} · {r.Endpoint}" + (r.Api.TokenEndpoint == null ? "" : $" · OAuth {r.Api.TokenEndpoint} · {r.Api.Scope}");

    public static void Validate(ResourceDefinition r)
    {
        if (r.Ssh is { } ssh)
        {
            if (r.Api != null || r.ProcessProfile != null || r.AllowedClients.Length == 0 ||
                r.CredentialKind != "SshPrivateKey" || r.AllowedDeliveries is not [DeliveryMode.SshBroker] ||
                (ssh.Command == null ? r.AllowedOperations is not ["ssh.agent"] || r.Environment == BrokerEnvironment.ProdAdmin
                    : r.AllowedOperations is not ["ssh.exec"] || string.IsNullOrWhiteSpace(ssh.Command) ||
                      ssh.Command.Length > 512 || ssh.Command.Any(char.IsControl)) || !Uri.TryCreate(r.Endpoint, UriKind.Absolute, out var u) ||
                u.Scheme != "ssh" || u.Host.Length == 0 || u.Port == 0 || u.UserInfo.Length != 0 ||
                u.AbsolutePath != "/" || u.Query != "" || u.Fragment != "" ||
                !Regex.IsMatch(ssh.User ?? "", @"\A[A-Za-z0-9._-]{1,80}\z") ||
                !Regex.IsMatch(ssh.Fingerprint ?? "", @"\ASHA256:[a-zA-Z0-9+/]{43}\z") ||
                string.IsNullOrWhiteSpace(ssh.CredentialReference) || ssh.CredentialReference.Any(char.IsControl) ||
                ssh.CredentialReference.StartsWith("local/", StringComparison.OrdinalIgnoreCase))
                throw new BrokerException("invalid_ssh", "Check SSH endpoint, user, host key fingerprint and fixed command.");
        }
        if (r.Api is not { } a) return;
        if (r.ProcessProfile != null || r.AllowedDeliveries is not [DeliveryMode.ApiConnector] ||
            a.ExternalSource != null && (string.IsNullOrWhiteSpace(a.ExternalSource) || r.CredentialKind != "Token") ||
            a.RevocationEndpoint != null && (!Https(a.RevocationEndpoint) ||
                r.CredentialKind is not ("OAuthRefresh" or "OAuthTokens") || !Https(a.TokenEndpoint) ||
                new Uri(a.RevocationEndpoint).Authority != new Uri(a.TokenEndpoint!).Authority) ||
            !ValidTarget(r.AllowedOperations, a.Target) || !Https(r.Endpoint) ||
            string.IsNullOrWhiteSpace(a.CredentialReference) || a.CredentialReference.Any(char.IsControl) ||
            a.CredentialReference.StartsWith("local/", StringComparison.OrdinalIgnoreCase) ||
            r.AllowedClients.Length == 0 || !ValidAuthorization(r.CredentialKind, a))
            throw new BrokerException("invalid_connector", "Check target, HTTPS endpoints, credential, clients and operation.");
    }

    private static bool ValidTarget(IReadOnlyList<string> operations, string? target) => operations switch
    {
        ["teamcity.builds.latest"] => Regex.IsMatch(target ?? "", @"\A[A-Za-z0-9_]{1,128}\z"),
        ["jira.issue.status"] => Regex.IsMatch(target ?? "", @"\A[A-Z][A-Z0-9_]{1,63}-[1-9][0-9]{0,17}\z"),
        _ => false
    };

    private static bool ValidAuthorization(string kind, ApiProfile a) => kind switch
    {
        "Token" => a.TokenEndpoint == null && a.Scope == null && a.ClientId == null,
        "OAuthClient" => Https(a.TokenEndpoint) && a.ClientId == null && ValidScope(a.Scope),
        "OAuthTokens" or "OAuthRefresh" => Https(a.TokenEndpoint) && !string.IsNullOrWhiteSpace(a.ClientId) && ValidScope(a.Scope),
        _ => false
    };

    private static bool ValidScope(string? scope) => scope == null ||
        Regex.IsMatch(scope, @"\A[!-~]+( [!-~]+)*\z") && scope.Length <= 512;
}

public sealed partial class BrokerRuntime
{
    private static readonly HttpClient DefaultApiClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { MaxResponseContentBufferSize = 65536, Timeout = TimeSpan.FromSeconds(10) };

    private readonly ExternalSources _externalSources;
    private readonly HttpClient _apiClient;

    public async Task<ApiReadResult> ExecuteApiAsync(string principal, ApiExecuteInput input, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        GrantRecord grant;
        ResourceDefinition resource;
        SessionRecord session;
        lock (_gate)
        {
            SweepStateLocked();
            grant = GetActiveGrantLocked(principal, input.GrantId);
            session = GetSessionLocked(principal, grant.SessionId);
            resource = CheckVersion(_requests[grant.RequestId]);
            ApiProfiles.Validate(resource);
            if (grant.Delivery != DeliveryMode.ApiConnector || resource.Api == null ||
                grant.Operations.Count != 1 || !string.Equals(grant.Operations[0], resource.AllowedOperations[0], StringComparison.OrdinalIgnoreCase))
                throw new BrokerException("delivery_mismatch", "Expected a configured read-only connector grant.");
            if (!_consumedGrants.Add(grant.Id))
                throw new BrokerException("grant_consumed", "Grant has already been used.");
        }

        void CheckActive()
        {
            lock (_gate)
            {
                GetActiveGrantLocked(principal, grant.Id);
                GetSessionLocked(principal, grant.SessionId);
                CheckVersion(_requests[grant.RequestId]);
            }
        }

        Task Log(string decision) => AuditAsync("api.execute", principal, session.Project, resource.Id,
            session.Id, grant.RequestId, grant.Id, null, decision,
            new Dictionary<string, string?> { ["operation"] = resource.AllowedOperations[0] }, CancellationToken.None);

        try
        {
            await Log("started");
            lock (_gate)
            {
                CheckActive();
                _remoteCalls.Add(grant.Id, timeout);
            }
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp((grant.ExpiresAt - UtcNow()).TotalSeconds, 0, 20)));
            var token = await GetApiTokenAsync(resource, CheckActive, timeout.Token);
            CheckActive();
            var jira = resource.AllowedOperations[0] == "jira.issue.status";
            var url = resource.Endpoint!.TrimEnd('/') + (jira
                ? "/rest/api/3/issue/" + resource.Api.Target + "?fields=status"
                : "/app/rest/builds?locator=buildType:(id:" + resource.Api.Target + "),state:finished,count:1&fields=build(id,status)");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var data = await SendJsonAsync(request, timeout.Token);
            var item = jira ? data.RootElement : data.RootElement.GetProperty("build")[0];
            var status = jira ? item.GetProperty("fields").GetProperty("status").GetProperty("statusCategory").GetProperty("key").GetString()
                : item.GetProperty("status").GetString();
            var id = jira ? long.Parse(item.GetProperty("id").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                : item.GetProperty("id").GetInt64();
            if (id <= 0 || (jira ? status is not ("new" or "indeterminate" or "done" or "undefined")
                : status is not ("SUCCESS" or "FAILURE" or "UNKNOWN" or "ERROR")))
                throw new InvalidDataException();
            CheckActive();
            await Log("completed");
            return new(resource.AllowedOperations[0], id, status!);
        }
        catch (Exception ex)
        {
            await Log("failed");
            ct.ThrowIfCancellationRequested();
            if (ex is BrokerException) throw;
            throw new BrokerException("connector_failed", "Unable to complete the registered operation.");
        }
        finally { lock (_gate) _remoteCalls.Remove(grant.Id); }
    }

    private async Task<JsonDocument> SendJsonAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _apiClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidDataException();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct),
            new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
    }

    private async Task<string> GetApiTokenAsync(ResourceDefinition r, Action check, CancellationToken ct)
    {
        var api = r.Api!;
        if (api.ExternalSource != null)
        {
            check();
            return await _externalSources.ReadAsync(r, _apiClient, ct);
        }
        // Serialize refresh with vault edits so a late response cannot overwrite a manual rotation.
        await _editing.WaitAsync(ct);
        try
        {
            check();
            var reference = api.CredentialReference;
            var metadata = await _secrets.GetMetadataAsync(reference, ct);
            TypedCredentials.CheckMetadata(r, metadata);
            if (metadata!.ExpiresAt <= UtcNow()) throw new BrokerException("credential_expired", "Credential expired.");
            var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(await _secrets.ResolveAsync(reference, ct))!;
            if (r.CredentialKind == "Token")
            {
                var token = fields["token"];
                if (token.Any(char.IsWhiteSpace) || token.Any(char.IsControl)) throw new InvalidDataException();
                return token;
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, api.TokenEndpoint);
            var form = new Dictionary<string,string>();
            if (r.CredentialKind == "OAuthClient")
            {
                static string Escape(string value) => Uri.EscapeDataString(value).Replace("%20", "+");
                var auth = Escape(fields["clientId"]) + ":" + Escape(fields["clientSecret"]);
                request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(auth)));
                form["grant_type"] = "client_credentials";
            }
            else
            {
                form["grant_type"] = "refresh_token";
                form["client_id"] = api.ClientId!;
                form["refresh_token"] = fields["refreshToken"];
            }
            if (api.Scope != null) form["scope"] = api.Scope;
            request.Content = new FormUrlEncodedContent(form);
            check();
            using var response = await SendJsonAsync(request, ct);
            var root = response.RootElement;
            var access = root.GetProperty("access_token").GetString();
            if (string.IsNullOrWhiteSpace(access) || access.Any(char.IsWhiteSpace) || access.Any(char.IsControl) ||
                !string.Equals(root.GetProperty("token_type").GetString(), "Bearer", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            if (r.CredentialKind is "OAuthTokens" or "OAuthRefresh" && root.TryGetProperty("refresh_token", out var rotated))
            {
                fields["refreshToken"] = rotated.GetString()!;
                if (r.CredentialKind == "OAuthTokens") fields["accessToken"] = access;
                var encoded = TypedCredentials.Encode(new(reference, r.CredentialKind, fields, metadata.OwnerProject));
                await _secrets.PutAsync(Changed(metadata, "oauth.refresh", UtcNow()), encoded, CancellationToken.None);
            }
            if (root.TryGetProperty("expires_in", out var expiry) && expiry.GetInt64() <= 0 ||
                api.Scope != null && root.TryGetProperty("scope", out var scope) &&
                !api.Scope.Split(' ').ToHashSet(StringComparer.Ordinal).SetEquals(scope.GetString()!.Split(' ')))
                throw new InvalidDataException();
            return access;
        }
        finally { _editing.Release(); }
    }
}
