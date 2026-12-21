using System.Diagnostics;
using System.Text;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.BrokerHost;

public static class UnixNotifications
{
    private const string AppleScript = "on run argv\n display notification (item 1 of argv) with title \"Credential Broker\"\nend run";

    public static async Task RunAsync(BrokerRuntime runtime, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("CB_DESKTOP_NOTIFICATIONS") != "1") return;
        bool linux = OperatingSystem.IsLinux();
        bool mac = OperatingSystem.IsMacOS();
        if (!linux && !mac) return;
        if (linux && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) return;
        if (mac && (Console.IsInputRedirected || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TERM_PROGRAM")) &&
            string.IsNullOrEmpty(Environment.GetEnvironmentVariable("__CFBundleIdentifier")))) return;

        var notified = new HashSet<string>(StringComparer.Ordinal);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pending = runtime.ListPendingRequests();
                var active = pending.Select(r => r.RequestId).ToHashSet(StringComparer.Ordinal);
                notified.IntersectWith(active);
                var next = pending.FirstOrDefault(r => !notified.Contains(r.RequestId));
                if (next is not null)
                {
                    // Remember attempts as well, so a missing desktop service cannot cause a retry storm.
                    notified.Add(next.RequestId);
                    await SendAsync(next, linux, ct);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }

            try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
    }

    private static async Task SendAsync(PendingRequestView request, bool linux, CancellationToken ct)
    {
        string body = $"Client: {Clean(request.PrincipalId)} | Profile: {Clean(request.ProfileId ?? request.ResourceId)} | Environment: {request.Environment} | TTL: {request.RequestedTtlSeconds}s";
        var start = new ProcessStartInfo
        {
            FileName = linux ? "/usr/bin/notify-send" : "/usr/bin/osascript",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("CB_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        if (linux)
        {
            start.ArgumentList.Add("--");
            start.ArgumentList.Add("Credential Broker");
            start.ArgumentList.Add(body);
        }
        else
        {
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(AppleScript);
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(body);
        }
        using var process = Process.Start(start);
        if (process is null) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        // Drain output without retaining potentially untrusted process output.
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
        try { await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
        }
    }

    private static string Clean(string value)
    {
        var result = new StringBuilder();
        foreach (char c in value.Take(64))
            result.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ' ' ? c : '_');
        return result.Length == 0 ? "unknown" : result.ToString();
    }
}
