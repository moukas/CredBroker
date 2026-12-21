using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.Infrastructure;

/// <summary>
/// Persistent allowlist for logical local clients. Pairing binds a client ID and random bearer
/// token to the OS peer identity observed by the broker; public calls must prove possession.
/// </summary>
public sealed class ClientPairingStore
{
    private static readonly Regex SafeClientId = new("^[A-Za-z0-9._-]{1,80}$", RegexOptions.Compiled);
    private readonly object _gate = new();
    private readonly string _path;
    private readonly Dictionary<string, ClientRegistration> _clients;

    public ClientPairingStore(string home)
    {
        Directory.CreateDirectory(home);
        var clientDirectory = Path.Combine(home, "clients");
        Directory.CreateDirectory(clientDirectory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(clientDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _path = Path.Combine(clientDirectory, "registry.json");
        _clients = Load();
        RestrictFilePermissions();
    }

    public PairClientOutput Pair(string approverPrincipalId, PairClientInput input)
    {
        ValidateClientId(input.ClientId);
        var peerIdentity = PeerIdentityFromPrincipal(approverPrincipalId);
        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(tokenBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        CryptographicOperations.ZeroMemory(tokenBytes);
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        lock (_gate)
        {
            if (_clients.ContainsKey(input.ClientId))
                throw new BrokerException("client_already_paired", $"Client '{input.ClientId}' is already paired.");

            _clients.Add(input.ClientId, new ClientRegistration(peerIdentity, tokenHash, DateTimeOffset.UtcNow, input.CodexThreads));
            try
            {
                Save();
            }
            catch
            {
                _clients.Remove(input.ClientId);
                throw;
            }
        }

        return new PairClientOutput(input.ClientId, token, peerIdentity);
    }

    private readonly Dictionary<string, (string ClientId, string Conversation, string Scope, DateTimeOffset Until)> _bindings = new();

    public ClientView[] List()
    {
        lock (_gate)
            return _clients.Select(c => new ClientView(c.Key, c.Value.PairedAt, c.Value.PeerIdentity, c.Value.CodexThreads)).ToArray();
    }

    // A delegated host can only mint a NEW scope for its own client. A thread ID
    // is a display identity, never a lookup key for an existing authorization.
    public PairClientOutput OpenCodexThread(string principal, string? token, CodexThreadInput input)
    {
        lock (_gate)
        {
            Authenticate(principal, token);
            var id = ClientIdFromPrincipal(principal);
            if (!_clients[id].CodexThreads)
                throw new BrokerException("host_not_enabled", "Pair a dedicated Codex host first.");
            if (!Guid.TryParseExact(input.ThreadId, "D", out var guid) || guid == Guid.Empty || guid.ToString("D") != input.ThreadId)
                throw new BrokerException("invalid_thread", "Expected a canonical Codex thread ID.");
            return Bind(principal, new BindConversationInput(id, input.ThreadId));
        }
    }

    public PairClientOutput Bind(string principal, BindConversationInput input)
    {
        ValidateClientId(input.ClientId);
        ValidateClientId(input.ConversationId);
        lock (_gate)
        {
            if (!_clients.TryGetValue(input.ClientId, out var client) ||
                client.PeerIdentity != PeerIdentityFromPrincipal(principal))
                throw new BrokerException("client_not_paired", "Pair this client under the current identity first.");
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
            foreach (var key in _bindings.Where(x => x.Value.Until <= DateTimeOffset.UtcNow).Select(x => x.Key).ToArray())
                _bindings.Remove(key);
            _bindings.Add(hash, (input.ClientId, input.ConversationId, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddHours(24)));
            return new PairClientOutput(input.ClientId, token, client.PeerIdentity);
        }
    }

    public (string Principal, string? Conversation) Resolve(string principalId, string? suppliedToken)
    {
        lock (_gate)
        {
            if (suppliedToken is { Length: 64 } &&
                _bindings.TryGetValue(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(suppliedToken))), out var bound) &&
                bound.Until > DateTimeOffset.UtcNow && bound.ClientId == ClientIdFromPrincipal(principalId) &&
                _clients.TryGetValue(bound.ClientId, out var client) && client.PeerIdentity == PeerIdentityFromPrincipal(principalId))
                return (principalId + "|scope:" + bound.Scope, bound.Conversation);
            Authenticate(principalId, suppliedToken);
            if (_clients[ClientIdFromPrincipal(principalId)].CodexThreads)
                throw new BrokerException("thread_required", "The host token can only open a new Codex thread.");
            return (principalId, null);
        }
    }

    public void Authenticate(string principalId, string? suppliedToken)
    {
        var clientId = ClientIdFromPrincipal(principalId);
        var peerIdentity = PeerIdentityFromPrincipal(principalId);

        lock (_gate)
        {
            if (!_clients.TryGetValue(clientId, out var registration))
                throw new BrokerException("client_not_paired", "This local client is not paired with the broker.");

            if (!string.Equals(registration.PeerIdentity, peerIdentity, StringComparison.Ordinal))
                throw new BrokerException("client_peer_mismatch", "This paired client is being used by a different OS peer identity.");

            if (string.IsNullOrEmpty(suppliedToken) || suppliedToken.Length > 256)
                throw new BrokerException("client_auth_failed", "The paired client token is missing or invalid.");

            var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(suppliedToken));
            var expectedHash = Convert.FromHexString(registration.TokenHash);
            if (!CryptographicOperations.FixedTimeEquals(suppliedHash, expectedHash))
                throw new BrokerException("client_auth_failed", "The paired client token is missing or invalid.");
        }
    }

    public string Revoke(RevokeClientInput input)
    {
        ValidateClientId(input.ClientId);
        lock (_gate)
        {
            if (!_clients.Remove(input.ClientId, out var registration))
                throw new BrokerException("client_not_paired", $"Client '{input.ClientId}' is not paired.");
            try
            {
                Save();
            }
            catch
            {
                _clients.Add(input.ClientId, registration);
                throw;
            }

            foreach (var key in _bindings.Where(x => x.Value.ClientId == input.ClientId).Select(x => x.Key).ToArray())
                _bindings.Remove(key);
            return $"{registration.PeerIdentity}|client:{input.ClientId}";
        }
    }

    private Dictionary<string, ClientRegistration> Load()
    {
        if (!File.Exists(_path))
            return new Dictionary<string, ClientRegistration>(StringComparer.Ordinal);

        var clients = JsonSerializer.Deserialize<Dictionary<string, ClientRegistration>>(
            File.ReadAllText(_path), BrokerJson.Options);
        if (clients is null)
            throw new InvalidDataException("Client pairing registry is invalid.");

        foreach (var (clientId, registration) in clients)
        {
            ValidateClientId(clientId);
            if (registration is null || string.IsNullOrWhiteSpace(registration.PeerIdentity) ||
                registration.TokenHash is null || !Regex.IsMatch(registration.TokenHash, "^[0-9A-F]{64}$"))
                throw new InvalidDataException("Client pairing registry contains an invalid registration.");
        }

        return new Dictionary<string, ClientRegistration>(clients, StringComparer.Ordinal);
    }

    private void Save()
    {
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_clients, BrokerJson.Options), new UTF8Encoding(false));
        SetFilePermissions(temporaryPath);
        File.Move(temporaryPath, _path, overwrite: true);
        SetFilePermissions(_path);
    }

    private void RestrictFilePermissions()
    {
        if (File.Exists(_path))
            SetFilePermissions(_path);
    }

    private void SetFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private static void ValidateClientId(string clientId)
    {
        if (string.IsNullOrEmpty(clientId) || !SafeClientId.IsMatch(clientId))
            throw new BrokerException("invalid_client_id", "Client ID must contain 1-80 letters, digits, dots, underscores or hyphens.");
    }

    private static string ClientIdFromPrincipal(string principalId)
    {
        var marker = principalId.LastIndexOf("|client:", StringComparison.Ordinal);
        if (marker < 0)
            throw new BrokerException("invalid_principal", "Local peer principal is malformed.");
        var clientId = principalId[(marker + "|client:".Length)..];
        ValidateClientId(clientId);
        return clientId;
    }

    private static string PeerIdentityFromPrincipal(string principalId)
    {
        var marker = principalId.LastIndexOf("|client:", StringComparison.Ordinal);
        if (marker <= 0)
            throw new BrokerException("invalid_principal", "Local peer principal is malformed.");
        return principalId[..marker];
    }

    private sealed record ClientRegistration(string PeerIdentity, string TokenHash, DateTimeOffset PairedAt, bool CodexThreads = false);
}
