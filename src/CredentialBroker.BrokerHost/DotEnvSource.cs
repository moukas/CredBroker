using System.Text;
using CredentialBroker.Core;

namespace CredentialBroker.BrokerHost;

internal static class DotEnvSource
{
    // One file and client explicitly chosen by the local operator. No path parameter on public RPC.
    private static readonly string? PathName = Environment.GetEnvironmentVariable("CB_ENV_FILE");
    private static readonly string? Client = Environment.GetEnvironmentVariable("CB_ENV_CLIENT");

    public static bool Enabled(string client) => !string.IsNullOrWhiteSpace(Client) && client == Client &&
        !string.IsNullOrWhiteSpace(PathName) && Path.IsPathFullyQualified(PathName);

    public static string Read(string client)
    {
        try
        {
            if (Enabled(client) && new FileInfo(PathName!) is { Exists: true, LinkTarget: null, Length: <= 65536 })
            {
                using var stream = File.OpenRead(PathName!);
                var bytes = new byte[65537];
                try
                {
                    var n = stream.ReadAtLeast(bytes, bytes.Length, false);
                    if (n < bytes.Length) return new UTF8Encoding(false, true).GetString(bytes, 0, n);
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        throw new BrokerException("env_unavailable", "Configured dotenv source is unavailable.");
    }

    public static object Suggestions(string client) => Enabled(client)
        ? new { configured = true, keys = ProposalSecrets.Suggestions(Read(client)) }
        : new { configured = false, keys = Array.Empty<string>() };
}
