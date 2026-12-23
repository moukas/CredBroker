using static CredentialBroker.Contracts.UiLanguage;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    private volatile SecurityPreferences _security = new();
    public SecurityPreferences Security => _security;

    private ApprovalMode Mode(ResourceDefinition resource) =>
        (ApprovalMode)Math.Max((int)DefaultPolicyEngine.EffectiveMode(resource), (int)Security.Minimum(resource.Environment));

    public Task AuthorizeBackupAsync(string summary, CancellationToken ct) =>
        VerifyIdentityAsync(new IdentityChallenge(NewId("backup"), summary, "local-admin",
            ["backup.authorize"], 0, false, null, BrokerEnvironment.ProdAdmin, null), ct);

    public async Task<T> WithStableVaultAsync<T>(Func<ResourceDefinition[], SecurityPreferences, Task<T>> action, CancellationToken ct)
    {
        await _editing.WaitAsync(ct);
        try { return await action(_resources.List().ToArray(), Security); }
        finally { _editing.Release(); }
    }

    public Task VerifyOperatorAsync(string operation, CancellationToken ct) =>
        VerifyIdentityAsync(new IdentityChallenge(NewId("security"), operation, "local-admin",
            ["security.verify"], 0, false, null, BrokerEnvironment.LocalTest, null), ct);

    public async Task<SecurityPreferences> SetSecurityAsync(SecurityPreferences next, Action<SecurityPreferences> persist, CancellationToken ct)
    {
        if (!next.Valid()) throw new BrokerException("invalid_security", "Invalid security preferences.");
        if (next.Revision != Security.Revision) throw new BrokerException("stale_security", "Reload security preferences.");
        await VerifyOperatorAsync(T("Změna nastavení zabezpečení"), ct);
        await _editing.WaitAsync(ct);
        try
        {
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                var old = Security;
                if (old.Revision != next.Revision) throw new BrokerException("stale_security", "Reload security preferences.");
                next = next with { Revision = Guid.NewGuid().ToString("N") };
                // Invalidate before publishing the new policy. An I/O error cannot leave a weaker grant running.
                InvalidateLocked(r => old.Minimum(r.Environment) != next.Minimum(r.Environment) ||
                    r.Environment == BrokerEnvironment.Prod && old.AllowProdConversation != next.AllowProdConversation);
                persist(next);
                _security = next;
            }
        }
        finally { _editing.Release(); }
        PendingChanged?.Invoke();
        await AuditAsync("security.update", "local-admin", null, null, null, null, null, null,
            "saved", new Dictionary<string, string?> { ["revision"] = next.Revision }, CancellationToken.None);
        return next;
    }
}
