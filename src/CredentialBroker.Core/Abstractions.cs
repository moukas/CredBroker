using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public interface ISecretStore
{
    Task PutAsync(SecretMetadata metadata, string plaintext, CancellationToken cancellationToken = default);
    Task PutIfAbsentAsync(SecretMetadata metadata, string plaintext, CancellationToken cancellationToken = default);
    Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default);
    Task<SecretMetadata?> GetMetadataAsync(string reference, CancellationToken cancellationToken = default);
    Task DeleteAsync(string reference, CancellationToken cancellationToken = default);
}

public interface IManagedSecretStore : ISecretStore
{
    Task<string> ResolvePendingRevocationAsync(string reference, string revision, CancellationToken ct);
    Task<SecretMetadata[]> ListMetadataAsync(CancellationToken ct);
    Task UpdateMetadataAsync(SecretMetadata metadata, CancellationToken ct);
}

public sealed record ProcessSpec(
    string Executable,
    string? WorkingDirectory,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment, string? Isolation = null);

public sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(
        string executionId,
        ProcessSpec spec,
        CancellationToken cancellationToken = default);

    Task StopAsync(string executionId, CancellationToken cancellationToken = default);
}

public interface IAuditSink
{
    Task WriteAsync(AuditEvent evt, CancellationToken cancellationToken = default);
}

public interface IBrokerStateStore
{
    BrokerPersistentState Load();
    void Save(BrokerPersistentState state);
}

public interface IResourceRegistry
{
    IReadOnlyList<ResourceDefinition> List();
    ResourceDefinition? Find(string id);
}

public sealed record PolicyDecision(
    bool Allowed,
    bool RequiresApproval,
    int EffectiveTtlSeconds,
    string EnforcementMode,
    string RevocationGuarantee,
    string? DenyReason);

public interface IPolicyEngine
{
    PolicyDecision Evaluate(ResourceDefinition resource, AccessRequestInput request);
    int ClampApprovalTtl(ResourceDefinition resource, int requestedTtlSeconds, int? approverTtlSeconds);
}
