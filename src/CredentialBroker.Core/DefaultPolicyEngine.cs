using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed class DefaultPolicyEngine : IPolicyEngine
{
    public static ApprovalMode EffectiveMode(ResourceDefinition resource)
    {
        if (resource.Environment == BrokerEnvironment.ProdAdmin || resource.ApprovalMode == ApprovalMode.Identity)
            return ApprovalMode.Identity;
        if (resource.Environment == BrokerEnvironment.Prod || resource.ProcessProfile?.ScriptMode != null)
            return ApprovalMode.Manual;
        return resource.ApprovalMode;
    }

    public PolicyDecision Evaluate(ResourceDefinition resource, AccessRequestInput request)
    {
        if (request.Operations.Count == 0)
            return Deny("At least one operation is required.");

        var allowedOps = new HashSet<string>(resource.AllowedOperations, StringComparer.OrdinalIgnoreCase);
        if (request.Operations.Any(op => !allowedOps.Contains(op)))
            return Deny("One or more requested operations are not registered for this resource.");

        if (!resource.AllowedDeliveries.Contains(request.Delivery))
            return Deny("Requested delivery mode is not registered for this resource.");

        if (!Enum.IsDefined(resource.Environment) || !Enum.IsDefined(resource.ApprovalMode))
            return Deny("Invalid environment or approval mode.");
        if (resource.Environment == BrokerEnvironment.ProdAdmin && request.Reusable)
            return Deny("Production administration requires a new verification for every use.");
        var (defaultTtl, maxTtl) = resource.Environment switch
        {
            BrokerEnvironment.LocalTest => (14400, 28800),
            BrokerEnvironment.Dev => (3600, 14400),
            BrokerEnvironment.Staging => (1800, 3600),
            BrokerEnvironment.Prod or BrokerEnvironment.ProdAdmin => (900, 1800),
            _ => (900, 900)
        };

        maxTtl = Math.Min(maxTtl, resource.MaxTtlSeconds ?? maxTtl);
        var requested = request.RequestedTtlSeconds <= 0 ? defaultTtl : request.RequestedTtlSeconds;
        var ttl = Math.Clamp(requested, 1, maxTtl);
        var requiresApproval = request.Reusable || EffectiveMode(resource) != ApprovalMode.Auto;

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
            BrokerEnvironment.Prod or BrokerEnvironment.ProdAdmin => 30 * 60,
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
