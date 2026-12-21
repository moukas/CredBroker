using System.Security.Cryptography;
using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    private readonly Dictionary<(string Consent, string Key), (string Digest, string Execution)> _runs = new();

    private readonly SemaphoreSlim _editing = new(1, 1);
    private string? _rotating;
    private readonly Dictionary<string, long> _credentialVersions = new(StringComparer.OrdinalIgnoreCase);
    private long CredentialRevision(ResourceDefinition resource) => _credentialVersions.GetValueOrDefault(resource.Id);

    // Take all three views under one lock so a concurrent decision cannot appear twice.
    public AdminSnapshot Snapshot()
    {
        lock (_gate)
            return new(ListPendingRequests(), Inventory(), ListResources());
    }

    private void InvalidateLocked(Func<ResourceDefinition, bool> matches)
    {
        var ids = _resources.List().Where(matches).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var request in _requests.Values.Where(r => ids.Contains(r.ResourceId) &&
                     r.State == AccessRequestState.Pending).ToArray())
            _requests[request.Id] = request with { State = AccessRequestState.Cancelled, DecisionAt = UtcNow() };
        foreach (var grant in _grants.Values.Where(g => ids.Contains(g.ResourceId) && g.State == GrantState.Active).ToArray())
            _grants[grant.Id] = grant with { State = GrantState.Revoked };
        foreach (var holder in _executions.Values.Where(h => ids.Contains(h.View.ResourceId) &&
                     h.View.State is ExecutionState.Running or ExecutionState.Starting))
            holder.Cancellation.Cancel();
        PersistStateLocked();
    }

    public bool MatchesRegistry(IResourceRegistry registry)
    {
        lock (_gate)
            return registry.List().Count == _resources.List().Count && registry.List().All(r =>
                _resources.Find(r.Id) is { } current && VersionOf(r) == VersionOf(current));
    }

    public async Task ReplaceRegistryAsync(IResourceRegistry next, Action commit, CancellationToken cancellationToken, string? resourceId = null, string? securityRevision = null)
    {
        await _editing.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
            {
                if (securityRevision != null && securityRevision != Security.Revision)
                    throw new BrokerException("stale_security", "Security preferences changed.");
                InvalidateLocked(r => next.Find(r.Id) is not { } current || VersionOf(current) != VersionOf(r));
                commit();
                _resources = next;
            }
        }
        finally { _editing.Release(); }
        await AuditAsync("registry.replace", "local-admin", null, resourceId, null, null, null, null, "updated",
            new Dictionary<string, string?>(), cancellationToken);
    }

    private static bool SupportsPlatform(ProcessProfileDefinition profile) =>
        profile.Platforms.ContainsKey("default") || profile.Platforms.ContainsKey(
            OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux");

    private static string? Workload(ProcessProfileDefinition? profile)
    {
        if (profile == null || !SupportsPlatform(profile)) return null;
        var launch = ProcessProfileResolver.Resolve(profile);
        return launch.ScriptSha256 == null ? launch.Executable :
            $"{launch.Executable} · {launch.FixedArguments.Last()} · SHA256 {launch.ScriptSha256}";
    }

    private static bool BelongsTo(string actual, string client) =>
        actual == client || actual.StartsWith(client + "|scope:", StringComparison.Ordinal);

    private static bool Visible(ResourceDefinition resource, string? principal) =>
        principal == null || resource.AllowedClients.Length == 0 ||
        resource.AllowedClients.Contains(principal.Split("|client:").Last().Split("|scope:")[0], StringComparer.Ordinal);

    private static string Digest(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, BrokerJson.Options)));

    private static string VersionOf(ResourceDefinition resource) => Digest(new { policy = 4, resource });

    private bool CurrentVersion(AccessRequestRecord request) =>
        _resources.Find(request.ResourceId) is { } current && Visible(current, request.PrincipalId) &&
        request.ProfileVersion == VersionOf(current);

    private ResourceDefinition CheckVersion(AccessRequestRecord request)
    {
        if (!CurrentVersion(request) || (_rotating != null &&
            _resources.Find(request.ResourceId)?.ProcessProfile?.References().Contains(_rotating) == true))
            throw new BrokerException("profile_changed", "Request a new decision for the current profile.");
        return _resources.Find(request.ResourceId)!;
    }

    public AccessInventory Inventory(string? principal = null)
    {
        lock (_gate)
        {
            SweepStateLocked();
            var sessions = _sessions.Values.Where(s => s.ExpiresAt > UtcNow() &&
                (principal == null || s.PrincipalId == principal)).ToArray();
            var grants = _grants.Values.Where(g => g.State == GrantState.Active &&
                (principal == null || g.PrincipalId == principal)).ToArray();
            var ids = grants.Select(g => g.Id).ToHashSet();
            return new(sessions, grants, _executions.Values.Select(h => h.View)
                .Where(e => ids.Contains(e.GrantId))
                .Select(e => new ExecutionSummary(e.Id, e.GrantId, e.ResourceId, e.State, e.CreatedAt)).ToArray());
        }
    }
}
