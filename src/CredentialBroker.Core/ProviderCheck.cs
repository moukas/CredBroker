using System.Net;
using System.Net.Http.Headers;

namespace CredentialBroker.Core;

// Never use a URL supplied by the UI or follow redirects with credentials.
internal static class ProviderCheck
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    }) { Timeout = TimeSpan.FromSeconds(8) };

    internal static async Task VerifyAsync(string provider, string token, CancellationToken ct)
    {
        var url = provider switch
        {
            "GitHub" => "https://api.github.com/user",
            "GitLab" => "https://gitlab.com/api/v4/user",
            _ => throw new BrokerException("provider_unsupported", "No approved endpoint.")
        };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("CredBroker/1.0");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
                token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? token[7..] : token);
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new BrokerException("provider_denied", "Provider denied this operation.");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new BrokerException("provider_unavailable", "Verification unavailable.");
        }
        catch (Exception ex) when (ex is HttpRequestException or FormatException or ArgumentException or TaskCanceledException)
        {
            throw new BrokerException("provider_unavailable", "Verification unavailable.");
        }
    }
}
