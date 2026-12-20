using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed class DefaultPolicyEngine : IPolicyEngine
{
    public PolicyDecision Evaluate(ResourceDefinition resource, AccessRequestInput request)
    {
        if (request.Operations.Count == 0)
            return Deny("At least one operation is required.");

        var allowedOps = new HashSet<string>(resource.AllowedOperations, StringComparer.OrdinalIgnoreCase);
        if (request.Operations.Any(op => !allowedOps.Contains(op)))
            return Deny("One or more requested operations are not registered for this resource.");

        if (!resource.AllowedDeliveries.Contains(request.Delivery))
            return Deny("Requested delivery mode is not registered for this resource.");

        var (defaultTtl, maxTtl, manual) = resource.Environment switch
        {
            BrokerEnvironment.LocalTest => (4 * 3600, 8 * 3600, false),
            BrokerEnvironment.Dev       => (3600, 4 * 3600, false),
            BrokerEnvironment.Staging   => (30 * 60, 60 * 60, true),
            BrokerEnvironment.Prod      => (15 * 60, 30 * 60, true),
            _                           => (15 * 60, 15 * 60, true)
        };

        maxTtl = Math.Min(maxTtl, resource.MaxTtlSeconds ?? maxTtl);
        var requested = request.RequestedTtlSeconds <= 0 ? defaultTtl : request.RequestedTtlSeconds;
        var ttl = Math.Clamp(requested, 1, maxTtl);
        var requiresApproval = resource.ProcessProfile?.ScriptMode != null || request.Reusable || manual || resource.ApprovalMode == ApprovalMode.Manual;

        var enforcement = request.Delivery switch
        {
            DeliveryMode.ProcessEnv => "process-lifetime + broker grant",
            DeliveryMode.ApiConnector => "broker-mediated operation",
            DeliveryMode.SshBroker => "broker-mediated SSH session",
            DeliveryMode.TemporaryFile => "broker-managed compatibility file",
            _ => "broker grant"
        };

        var revocation = request.Delivery switch
        {
            DeliveryMode.ProcessEnv => "Stops broker-managed process; cannot invalidate a copied static token by itself.",
            DeliveryMode.ApiConnector => "Blocks new broker calls; completed remote effects remain.",
            DeliveryMode.SshBroker => "Closes broker session; detached remote work may remain.",
            DeliveryMode.TemporaryFile => "Removes broker file and blocks reuse; copies may remain.",
            _ => "Blocks broker-mediated reuse."
        };

        return new PolicyDecision(true, requiresApproval, ttl, enforcement, revocation, null);
    }

    public int ClampApprovalTtl(ResourceDefinition resource, int requestedTtlSeconds, int? approverTtlSeconds)
    {
        var max = resource.Environment switch
        {
            BrokerEnvironment.LocalTest => 8 * 3600,
            BrokerEnvironment.Dev => 4 * 3600,
            BrokerEnvironment.Staging => 60 * 60,
            BrokerEnvironment.Prod => 30 * 60,
            _ => 15 * 60
        };

        max = Math.Min(max, resource.MaxTtlSeconds ?? max);
        var requested = requestedTtlSeconds <= 0 ? max : Math.Min(requestedTtlSeconds, max);
        var approved = approverTtlSeconds is > 0 ? Math.Min(approverTtlSeconds.Value, requested) : requested;
        return Math.Clamp(approved, 1, max);
    }

    private static PolicyDecision Deny(string reason) =>
        new(false, false, 0, "denied", "none", reason);
}
