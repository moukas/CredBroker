namespace CredentialBroker.Contracts;

public sealed record OpenSessionInput(string Project, int? TtlSeconds = null, string? ConversationId = null);
public sealed record OpenSessionOutput(string SessionId, DateTimeOffset ExpiresAt, bool VerifiedConversation = false);

public sealed record AccessRequestInput(
    string SessionId,
    string ResourceId,
    IReadOnlyList<string> Operations,
    int RequestedTtlSeconds,
    DeliveryMode Delivery,
    string? Reason = null,
    string? IdempotencyKey = null, bool Reusable = false, BrokerEnvironment? Environment = null);

public sealed record AccessRequestOutput(
    string RequestId,
    AccessRequestState State,
    string? GrantId,
    DateTimeOffset? ExpiresAt,
    string EffectivePermissions,
    string EnforcementMode,
    string RevocationGuarantee, string? ConsentId = null);

public sealed record AccessStatusInput(string Id);

public sealed record AgentEndpoint(string Socket, DateTimeOffset ExpiresAt);
public sealed record SshExecuteInput(string GrantId);
public sealed record SshExecuteOutput(int ExitCode, string Stdout, string Stderr);
public sealed record ApiExecuteInput(string GrantId);
public sealed record ApiReadResult(string Operation, long Id, string Status);

public sealed record ProcessRunInput(
    string GrantId,
    IReadOnlyList<string>? AdditionalArguments = null,
    IReadOnlyDictionary<string, string>? SecretBindings = null, string? ConsentId = null, string? ExecutionKey = null);

public sealed record ProcessRunOutput(string ExecutionId, ExecutionState State);

public sealed record ExecutionStatusInput(string ExecutionId);

public sealed record SecretGenerateInput(
    string SessionId,
    string RunId,
    string Name,
    int? TtlSeconds = null);

public sealed record SecretGenerateOutput(string SecretReference, DateTimeOffset ExpiresAt);

public sealed record ReleaseGrantInput(string GrantId);
public sealed record CloseSessionInput(string SessionId);

public sealed record PendingRequestView(
    string RequestId,
    string PrincipalId,
    string Project,
    string ResourceId,
    string ResourceDisplayName,
    BrokerEnvironment Environment,
    IReadOnlyList<string> Operations,
    DeliveryMode Delivery,
    string? Reason,
    int RequestedTtlSeconds,
    DateTimeOffset CreatedAt, string? ConversationId = null, bool VerifiedConversation = false,
    bool Reusable = false, string? Endpoint = null, string? ProfileId = null, string? Version = null, string? ScriptMode = null, string? Workload = null, string[]? Permissions = null, string? SessionId = null, DateTimeOffset? Deadline = null, string? CredentialKind = null, string[]? EnvironmentVariables = null, ApprovalMode ApprovalMode = ApprovalMode.Manual,
    ProposalView? Proposal = null);

public sealed record ApproveRequestInput(string RequestId, int? TtlSeconds = null, string? Approver = null, bool Reusable = false);
public sealed record DenyRequestInput(string RequestId, string? Reason = null, string? Approver = null);
public sealed record RevokeGrantInput(string GrantId, string? Reason = null);
public sealed record PairClientInput(string ClientId, bool CodexThreads = false, string? ThreadHost = null);
public sealed record CodexThreadInput(string ThreadId);
public sealed record PairClientOutput(string ClientId, string ClientToken, string BoundPeerIdentity);
public sealed record RevokeClientInput(string ClientId);
public sealed record SecretPutInput(string Reference, string Value, string OwnerProject, int? TtlSeconds = null,
    string? ExpectedRevision = null, DateTimeOffset? ExpiresAt = null);
public sealed record SimpleStatusOutput(bool Success, string Status);

public sealed record ResourceView(
    string Id,
    string DisplayName,
    BrokerEnvironment Environment,
    IReadOnlyList<string> AllowedOperations,
    IReadOnlyList<DeliveryMode> AllowedDeliveries,
    ApprovalMode ApprovalMode,
    bool ProcessExecutionImplemented,
    string ServerId = "", string Endpoint = "", string ProfileId = "", string CredentialKind = "",
    string[]? Permissions = null, string? EnvironmentVariable = null, string Version = "", string? ScriptMode = null, int? MaxTtlSeconds = null, CredentialField[]? CredentialFields = null,
    string[]? Aliases = null, string? Purpose = null, bool CheckOnly = false,
    string? CredentialStatus = null, DateTimeOffset? CredentialExpiresAt = null, bool RequiresMigration = false);

public sealed record BindConversationInput(string ClientId, string ConversationId);
public sealed record AccessInventory(SessionRecord[] Sessions, GrantRecord[] Grants, ExecutionSummary[] Executions);
public sealed record ExecutionSummary(string Id, string GrantId, string ResourceId, ExecutionState State, DateTimeOffset CreatedAt);
public sealed record ClientView(string ClientId, DateTimeOffset PairedAt, string PeerIdentity, bool CodexThreads = false, string? ThreadHost = null);


public sealed record RegistryDocument(string Revision, string Json);
public sealed record AuditSummary(DateTimeOffset Timestamp, string EventType, string? ResourceId, string Decision, string? PrincipalId = null, string? RequestId = null, string? SessionId = null);

public sealed record AdminSnapshot(IReadOnlyList<PendingRequestView> Pending, AccessInventory Access, IReadOnlyList<ResourceView> Profiles);
