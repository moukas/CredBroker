using System.Text.Json.Serialization;

namespace CredentialBroker.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BrokerEnvironment
{
    LocalTest,
    Dev,
    Staging,
    Prod,
    Sandbox,
    ProdAdmin
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DeliveryMode
{
    ProcessEnv,
    ApiConnector,
    SshBroker,
    TemporaryFile
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApprovalMode
{
    Auto,
    Manual,
    Identity
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AccessRequestState
{
    Pending,
    Approved,
    Denied,
    Expired,
    Cancelled
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GrantState
{
    Active,
    Expired,
    Revoked
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExecutionState
{
    Starting,
    Running,
    Completed,
    Failed,
    Cancelled
}

public sealed record ProcessLaunchDefinition
{
    public string? ScriptSha256 { get; init; }
    public required string Executable { get; init; }
    public string? WorkingDirectory { get; init; }
    public IReadOnlyList<string> FixedArguments { get; init; } = Array.Empty<string>();
}

public sealed record ProcessProfileDefinition
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Isolation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CredentialReference { get; init; }
    public IEnumerable<string> References() => CredentialReference is { } reference
        ? [reference] : StaticSecretBindings.Values;

    public string? ScriptMode { get; init; }
    // Keys: windows, linux, macos, default. This keeps resource policy platform-neutral.
    public IReadOnlyDictionary<string, ProcessLaunchDefinition> Platforms { get; init; } =
        new Dictionary<string, ProcessLaunchDefinition>(StringComparer.OrdinalIgnoreCase);
    public bool AllowAdditionalArguments { get; init; }
    public IReadOnlyList<string> AllowedDynamicEnvironmentVariables { get; init; } = Array.Empty<string>();
    public IReadOnlyDictionary<string, string> StaticSecretBindings { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

public sealed record SshProfile(string CredentialReference, string User, string Fingerprint, string? Command);

public sealed record ApiProfile(string CredentialReference, string Target, string? TokenEndpoint = null,
    string? ClientId = null, string? Scope = null, string? RevocationEndpoint = null, string? ExternalSource = null);

public sealed record ResourceDefinition
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApiProfile? Api { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SshProfile? Ssh { get; init; }
    public IEnumerable<string> References() => Api is { } api
        ? api.ExternalSource == null ? [api.CredentialReference] : []
        : Ssh != null ? [Ssh.CredentialReference] : ProcessProfile?.References() ?? [];
    public required string Id { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Aliases { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Purpose { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CheckOnly { get; init; }
    public string? ServerId { get; init; }
    public string? Endpoint { get; init; }
    public string? ProfileId { get; init; }
    public string CredentialKind { get; init; } = "Token";
    public string[] Permissions { get; init; } = [];
    public string[] AllowedClients { get; init; } = [];
    public int? MaxTtlSeconds { get; init; }
    public required string DisplayName { get; init; }
    public required BrokerEnvironment Environment { get; init; }
    public IReadOnlyList<string> AllowedOperations { get; init; } = Array.Empty<string>();
    public IReadOnlyList<DeliveryMode> AllowedDeliveries { get; init; } = Array.Empty<DeliveryMode>();
    public ApprovalMode ApprovalMode { get; init; } = ApprovalMode.Manual;
    public ProcessProfileDefinition? ProcessProfile { get; init; }
}

public sealed record SessionRecord(
    string Id,
    string PrincipalId,
    string Project,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt, string? ConversationId = null, bool VerifiedConversation = false);

public sealed record BrokerPersistentState(
    int SchemaVersion,
    IReadOnlyList<SessionRecord> Sessions,
    IReadOnlyList<AccessRequestRecord> Requests,
    IReadOnlyDictionary<string, string> IdempotencyIndex);

public sealed record AccessRequestRecord(
    string Id,
    string PrincipalId,
    string SessionId,
    string Project,
    string ResourceId,
    IReadOnlyList<string> Operations,
    DeliveryMode Delivery,
    string? Reason,
    int RequestedTtlSeconds,
    string ContentHash,
    string? IdempotencyKey,
    AccessRequestState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecisionAt,
    string? DecisionReason, string? ProfileVersion = null, bool Reusable = false, DateTimeOffset? CredentialExpiry = null);

public sealed record GrantRecord(
    string Id,
    string RequestId,
    string PrincipalId,
    string SessionId,
    string ResourceId,
    IReadOnlyList<string> Operations,
    DeliveryMode Delivery,
    GrantState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string ApprovedBy,
    string EnforcementMode, bool IsConsent = false, string? ParentConsentId = null);

public sealed record ExecutionRecordView(
    string Id,
    string GrantId,
    string ResourceId,
    ExecutionState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    int? ExitCode,
    string Stdout,
    string Stderr);

public sealed record RevocationJob(string ResourceId, string Version, int Attempts, DateTimeOffset Due, bool Completed = false);

public sealed record SecretMetadata(
    string Reference,
    string OwnerProject,
    string? RunId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Disabled = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VaultChange[]? History = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExpirySource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Revision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ImportOrigin = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RevocationJob? Revocation = null);

public sealed record AuditEvent(
    string Id,
    DateTimeOffset Timestamp,
    string EventType,
    string PrincipalId,
    string? Project,
    string? ResourceId,
    string? SessionId,
    string? RequestId,
    string? GrantId,
    string? ExecutionId,
    string Decision,
    IReadOnlyDictionary<string, string?> Metadata);
