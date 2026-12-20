using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

// These interfaces define the next implementation boundaries. They are intentionally
// not loaded as arbitrary in-process plugins by the prototype.

public sealed record IssuerCapabilities(
    bool CanIssue,
    bool CanRenew,
    bool CanRevoke,
    TimeSpan? MinimumTtl,
    TimeSpan? MaximumTtl);

public sealed record IssuedCredential(
    string ProviderLeaseId,
    string SecretReference,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<string> EffectiveScopes);

public interface ICredentialIssuer
{
    string Name { get; }
    IssuerCapabilities Capabilities { get; }

    Task<IssuedCredential> IssueAsync(
        ResourceDefinition resource,
        IReadOnlyList<string> operations,
        TimeSpan requestedTtl,
        CancellationToken cancellationToken = default);

    Task RevokeAsync(
        string providerLeaseId,
        CancellationToken cancellationToken = default);
}

public sealed record ApiOperationRequest(
    string ResourceId,
    string Operation,
    IReadOnlyDictionary<string, object?> Parameters);

public sealed record ApiOperationResult(
    int StatusCode,
    object? Result,
    IReadOnlyDictionary<string, string> Metadata);

public interface IApiConnector
{
    string ConnectorType { get; }

    Task<ApiOperationResult> ExecuteAsync(
        ApiOperationRequest request,
        string credential,
        CancellationToken cancellationToken = default);
}

public sealed record SshOperationRequest(
    string ResourceId,
    string Operation,
    IReadOnlyDictionary<string, string> Parameters);

public sealed record SshOperationResult(
    int ExitCode,
    string Stdout,
    string Stderr);

public interface ISshExecutionBackend
{
    Task<SshOperationResult> ExecuteAsync(
        SshOperationRequest request,
        string privateKeyOrCertificate,
        CancellationToken cancellationToken = default);
}

public sealed record ApprovalChallenge(
    string RequestId,
    string ImmutableRequestHash,
    BrokerEnvironment Environment,
    string Summary);

public sealed record ApprovalDecision(
    bool Approved,
    string ApproverIdentity,
    int? TtlSeconds,
    DateTimeOffset DecidedAt);

public interface IApprovalProvider
{
    Task<ApprovalDecision> RequestApprovalAsync(
        ApprovalChallenge challenge,
        CancellationToken cancellationToken = default);
}

public interface IKeyProtector
{
    string Name { get; }
    byte[] Protect(ReadOnlySpan<byte> plaintext);
    byte[] Unprotect(ReadOnlySpan<byte> protectedData);
}
