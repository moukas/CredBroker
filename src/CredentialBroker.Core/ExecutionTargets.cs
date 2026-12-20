namespace CredentialBroker.Core;

public enum ExecutionTargetKind
{
    Local,
    PairedRemoteRunner
}

public sealed record ExecutionTargetDescriptor(
    string Id,
    ExecutionTargetKind Kind,
    string Platform,
    string TrustProfile,
    IReadOnlyList<string> Capabilities,
    DateTimeOffset? LastSeenAt);

public sealed record RemoteExecutionEnvelope(
    string ExecutionId,
    string ResourceId,
    string GrantId,
    DateTimeOffset NotAfter,
    ProcessSpec Process,
    IReadOnlyDictionary<string, string> SecretReferences);

/// <summary>
/// Contract for a future paired runner. The core intentionally exposes references here;
/// a concrete transport must exchange secrets through an authenticated encrypted channel
/// and must not serialize them into an LLM-visible protocol.
/// </summary>
public interface IExecutionBackend
{
    string TargetId { get; }
    Task<ProcessResult> RunAsync(string executionId, ProcessSpec spec, CancellationToken cancellationToken = default);
    Task StopAsync(string executionId, CancellationToken cancellationToken = default);
}
