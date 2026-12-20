using System.Security.Cryptography;
using System.Text;
using CredentialBroker.Core;

namespace CredentialBroker.BrokerHost;

public sealed class AdminTokenAuthenticator
{
    private readonly byte[] _expectedHash;

    public AdminTokenAuthenticator(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 32)
            throw new InvalidOperationException("CB_ADMIN_TOKEN must contain at least 32 characters and be supplied by a protected runtime secret source.");

        _expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
    }

    public void Authenticate(string? suppliedToken)
    {
        if (string.IsNullOrEmpty(suppliedToken) || suppliedToken.Length > 512)
            throw new BrokerException("admin_auth_failed", "Admin authentication failed.");

        var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(suppliedToken));
        if (!CryptographicOperations.FixedTimeEquals(suppliedHash, _expectedHash))
            throw new BrokerException("admin_auth_failed", "Admin authentication failed.");
    }
}
