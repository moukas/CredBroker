namespace CredentialBroker.Contracts;

public sealed record CredentialField(string Name, string Label, string EnvironmentVariable,
    bool Optional = false, bool Multiline = false);
public sealed record CredentialSpec(string Kind, string Label, CredentialField[] Fields);
public sealed record CredentialPutInput(string Reference, string CredentialKind,
    Dictionary<string, string> Fields, string OwnerProject, int? TtlSeconds = null,
    string? ExpectedRevision = null, DateTimeOffset? ExpiresAt = null);

public sealed record ConnectorSetup(string Operation, string Target, string? TokenEndpoint = null,
    string? ClientId = null, string? Scope = null, string? RevocationEndpoint = null);
public sealed record SshSetup(string User, string Fingerprint, string? Command);
public sealed record CreateAccessInput(string Server, string? Endpoint, string DisplayName,
    BrokerEnvironment Environment, ApprovalMode ApprovalMode, string[] Permissions, string ClientId,
    string? Executable, string[] Arguments, string CredentialKind, Dictionary<string, string> Fields, int? TtlSeconds,
    string[]? Aliases = null, string? Purpose = null, DateTimeOffset? ExpiresAt = null, ConnectorSetup? Connector = null, SshSetup? Ssh = null, bool Restricted = false);

public static class CredentialCatalog
{
    public static IReadOnlyList<CredentialSpec> Kinds { get; } =
    [
        new("Token", "Token / Bearer", [new("token", "Token", "TOKEN")]),
        new("Password", "Heslo", [new("password", "Heslo", "PASSWORD")]),
        new("UsernamePassword", "Uživatel a heslo", [
            new("username", "Uživatel", "CB_USERNAME"), new("password", "Heslo", "CB_PASSWORD")]),
        new("ApiKey", "API klíč", [new("apiKey", "API klíč", "API_KEY")]),
        new("ConnectionString", "Připojovací řetězec", [
            new("connectionString", "Připojovací řetězec", "CONNECTION_STRING")]),
        new("SshPrivateKey", "Soukromý klíč SSH", [
            new("privateKey", "Klíč OpenSSH nebo PEM", "SSH_PRIVATE_KEY", Multiline: true),
            new("passphrase", "Heslo klíče", "SSH_PASSPHRASE", true)]),
        new("Pfx", "Certifikát PFX / PKCS#12", [
            new("pfxBase64", "PFX v Base64", "PFX_BASE64", Multiline: true),
            new("password", "Heslo PFX", "PFX_PASSWORD", true)]),
        new("Pem", "Certifikát PEM", [
            new("certificate", "Certifikát PEM", "CERTIFICATE_PEM", Multiline: true),
            new("privateKey", "Soukromý klíč PEM", "PRIVATE_KEY_PEM", true, true),
            new("passphrase", "Heslo klíče", "PRIVATE_KEY_PASSPHRASE", true)]),
        new("OAuthClient", "OAuth · klient", [
            new("clientId", "ID klienta", "OAUTH_CLIENT_ID"), new("clientSecret", "Tajný klíč klienta", "OAUTH_CLIENT_SECRET")]),
        new("OAuthRefresh", "OAuth · obnovovací token", [new("refreshToken", "Obnovovací token", "OAUTH_REFRESH_TOKEN")]),
        new("OAuthTokens", "OAuth · dvojice tokenů", [
            new("accessToken", "Přístupový token", "OAUTH_ACCESS_TOKEN"), new("refreshToken", "Obnovovací token", "OAUTH_REFRESH_TOKEN")]),
        new("ServiceAccountJson", "Účet služby (JSON)", [new("json", "JSON účtu služby", "SERVICE_ACCOUNT_JSON", Multiline: true)])
    ];

    public static CredentialSpec? Find(string kind) => Kinds.FirstOrDefault(k => k.Kind == kind);

    public static bool AllowsProcess(string kind) =>
        kind is "Token" or "ApiKey" or "Password" or "UsernamePassword" or "ConnectionString";

    public static CredentialField[] DeliveryFields(string kind, string? mode) =>
        Find(kind)!.Fields.Select(field => mode == null ? field :
            field with { EnvironmentVariable = "CB_SCRIPT_" + field.Name.ToUpperInvariant() }).ToArray();
}
