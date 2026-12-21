using System.Net.Http.Json;
using CredentialBroker.Core;

namespace CredentialBroker.BrokerHost;

public static class ApprovalWebhook
{
    public static Uri? Endpoint(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    public static async Task SendAsync(HttpClient client, Uri endpoint, int count, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(endpoint,
            new { pending = count, highVolume = count >= 5 }, ct);
        if (!response.IsSuccessStatusCode) Console.Error.WriteLine("Approval webhook rejected.");
    }

    public static async Task RunAsync(BrokerRuntime runtime, CancellationToken ct)
    {
        var url = Environment.GetEnvironmentVariable("CB_HA_WEBHOOK_URL");
        if (string.IsNullOrWhiteSpace(url)) return;
        if (Endpoint(url) is not { } target)
        {
            Console.Error.WriteLine("Invalid approval webhook. Configure an HTTPS URL.");
            return;
        }

        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 16384
        };
        var seen = new HashSet<string>();
        var next = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                var ids = runtime.ListPendingRequests().Select(r => r.RequestId).ToHashSet();
                seen.IntersectWith(ids);
                if (ids.Count == seen.Count || DateTimeOffset.UtcNow < next) continue;
                seen = ids;
                next = DateTimeOffset.UtcNow.AddSeconds(10);
                await SendAsync(client, target, ids.Count, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A webhook URL can contain a secret. Never log the exception or request.
                Console.Error.WriteLine("Approval notification failed.");
            }
        }
    }
}
