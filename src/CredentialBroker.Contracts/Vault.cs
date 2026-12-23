namespace CredentialBroker.Contracts;

public sealed record VaultChange(DateTimeOffset At, string Action, string Actor);
public sealed record VaultItem(string Reference, string Revision, string Owner, string Kind,
    DateTimeOffset UpdatedAt, DateTimeOffset? ExpiresAt, string? ExpirySource, bool Disabled,
    ResourceView[] Profiles, VaultChange[] History, bool Missing = false, string? ImportOrigin = null, string? RevocationEndpoint = null, RevocationJob? Revocation = null)
{
    public string? Provider => Kind is "Token" or "OAuthTokens" && Profiles.Length > 0
        ? Profiles.All(p => p.Endpoint.TrimEnd('/').ToLowerInvariant() is "https://github.com" or "https://api.github.com") ? "GitHub"
        : Profiles.All(p => p.Endpoint.TrimEnd('/').Equals("https://gitlab.com", StringComparison.OrdinalIgnoreCase)) ? "GitLab"
        : null : null;
}
public sealed record VaultAction(string Reference, string Revision, string Action);

public sealed record VaultProfileEdit(string Id, string Version, string Name, string? Endpoint, string? Purpose,
    string[] Aliases, string[] Permissions, ApprovalMode ApprovalMode);
