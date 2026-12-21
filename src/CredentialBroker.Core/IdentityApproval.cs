using static CredentialBroker.Contracts.UiLanguage;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed record IdentityChallenge(string RequestId, string ResourceId, string Client, string[] Operations,
    int TtlSeconds, bool Reusable, string? ConversationId, BrokerEnvironment Environment, string? Workload);

public interface IIdentityVerifier
{
    Task<bool> VerifyAsync(IdentityChallenge challenge, CancellationToken cancellationToken);
}

public sealed partial class BrokerRuntime
{
    private readonly IIdentityVerifier? _identityVerifier;
    private readonly SemaphoreSlim _prompt = new(1, 1);

    // Called by the administrative editor before committing a new registry revision.
    // Include all edits: adding a second profile could also expose an existing credential.
    public Task AuthorizeRegistryEditAsync(string revision, CancellationToken ct, bool requireIdentity = false, ResourceDefinition? added = null)
    {
        if (!Security.VerifyEdits && !requireIdentity && !_resources.List().Any(r => Mode(r) == ApprovalMode.Identity))
            return Task.CompletedTask;
        if (added != null)
            return VerifyIdentityAsync(new IdentityChallenge(revision, added.DisplayName, added.AllowedClients.Single(),
                ["access.create"], 0, false, null, added.Environment, Workload(added.ProcessProfile)), ct);
        return VerifyIdentityAsync(new IdentityChallenge(revision, T("Změna registru chráněných profilů"),
            "local-admin", ["registry.replace"], 0, false, null, BrokerEnvironment.ProdAdmin, null), ct);
    }

    private async Task VerifyIdentityAsync(IdentityChallenge challenge, CancellationToken cancellationToken)
    {
        if (_identityVerifier == null)
            throw new BrokerException("identity_unavailable", "OS identity verification is unavailable.");
        if (!await _prompt.WaitAsync(0, cancellationToken))
            throw new BrokerException("identity_busy", "Another identity prompt is open.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            if (!await _identityVerifier.VerifyAsync(challenge, timeout.Token))
                throw new BrokerException("identity_denied", "OS verification was not confirmed.");
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BrokerException("identity_denied", "OS verification timed out.");
        }
        finally { _prompt.Release(); }
    }

    private (AccessRequestRecord Request, ResourceDefinition Resource, int Ttl) PendingApproval(ApproveRequestInput input)
    {
        SweepStateLocked();
        if (!_requests.TryGetValue(input.RequestId, out var request))
            throw new BrokerException("request_not_found", "Unknown request.");
        if (request.State != AccessRequestState.Pending)
            throw new BrokerException("invalid_state", $"Request is {request.State}, not pending.");
        var session = GetSessionLocked(request.PrincipalId, request.SessionId);
        var resource = CheckVersion(request);
        if (input.Reusable && (resource.Environment == BrokerEnvironment.ProdAdmin || resource.Environment == BrokerEnvironment.Prod && !Security.AllowProdConversation))
            throw new BrokerException("single_use_only", "Production administration is single-use.");
        if (input.Reusable && (!request.Reusable || !session.VerifiedConversation))
            throw new BrokerException("invalid_consent", "This request only allows a single use.");
        if (request.CredentialExpiry <= UtcNow())
            throw new BrokerException("credential_expired", "Credential expired.");
        return (request, resource, _policies.ClampApprovalTtl(resource, request.RequestedTtlSeconds, input.TtlSeconds));
    }
}
