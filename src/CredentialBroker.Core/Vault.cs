using static CredentialBroker.Contracts.UiLanguage;
using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    private static bool Uses(ResourceDefinition profile, string reference) =>
        profile.References().Contains(reference, StringComparer.Ordinal) == true;

    private static string VaultRevision(SecretMetadata? metadata, IEnumerable<ResourceView> profiles) =>
        Digest(new { metadata, profiles = profiles.Select(p => new { p.Id, p.Version }).OrderBy(p => p.Id, StringComparer.Ordinal) });

    public async Task<IReadOnlyList<ResourceView>> DiscoverAsync(string principal, CancellationToken ct)
    {
        if (_secrets is not IManagedSecretStore store) return ListResources(principal);
        var metadata = (await store.ListMetadataAsync(ct)).ToDictionary(m => m.Reference);
        lock (_gate)
        {
            return ListResources(principal).Select(p =>
            {
                var refs = _resources.Find(p.Id)?.References().ToArray() ?? [];
                if (refs.Length == 0) return p;
                var records = refs.Select(r => metadata.GetValueOrDefault(r)).ToArray();
                var expiry = records.Min(m => m?.ExpiresAt);
                var status = records.Any(m => m == null) ? "missing" : records.Any(m => m!.Disabled) ? "disabled" :
                    expiry <= UtcNow() ? "expired" : expiry == null ? "unknown_expiry" : "stored";
                return p with { CredentialStatus = status, CredentialExpiresAt = expiry };
            }).ToArray();
        }
    }

    public async Task<VaultItem[]> VaultAsync(CancellationToken ct)
    {
        if (_secrets is not IManagedSecretStore store) throw new BrokerException("unsupported", "No vault inventory.");
        var stored = (await store.ListMetadataAsync(ct)).Where(m => m.Kind != "generated").ToDictionary(m => m.Reference);
        lock (_gate)
        {
            var views = ListResources().ToDictionary(p => p.Id);
            var links = _resources.List().SelectMany(p => p.References()
                .Distinct().Select(reference => (reference, profile: views[p.Id]))).ToLookup(x => x.reference, x => x.profile);
            return stored.Keys.Union(links.Select(g => g.Key)).Where(r => !r.StartsWith("local/", StringComparison.OrdinalIgnoreCase))
                .Select(reference =>
                {
                    var m = stored.GetValueOrDefault(reference);
                    var profiles = links[reference].ToArray();
                    var kind = m == null ? profiles.FirstOrDefault(p => p.CredentialFields != null || p.RequiresMigration || p.AllowedDeliveries.Contains(DeliveryMode.SshBroker) || p.AllowedDeliveries.Contains(DeliveryMode.ApiConnector))?.CredentialKind ?? "imported"
                        : m.Kind.StartsWith(TypedCredentials.Prefix, StringComparison.Ordinal) ? m.Kind[TypedCredentials.Prefix.Length..] : m.Kind;
                    return new VaultItem(reference, VaultRevision(m, profiles), m?.OwnerProject ?? "local", kind,
                        m?.CreatedAt ?? default, m?.ExpiresAt, m?.ExpirySource, m?.Disabled ?? false,
                        profiles, m?.History ?? [], m == null, m?.ImportOrigin,
                        profiles.Length == 1 ? _resources.Find(profiles[0].Id)?.Api?.RevocationEndpoint : null, m?.Revocation);
                }).ToArray();
        }
    }

    private async Task AuthorizeVaultAsync(string reference, string? revision, SecretMetadata? current, string action, CancellationToken ct)
    {
        var affected = _resources.List().Where(r => Uses(r, reference)).ToArray();
        var ids = affected.Select(r => r.Id).ToHashSet();
        if (revision != null && revision != VaultRevision(current, ListResources().Where(p => ids.Contains(p.Id))))
            throw new BrokerException("stale_vault", "The credential or affected profiles have changed.");
        if (affected.FirstOrDefault(r => Mode(r) == ApprovalMode.Identity) is { } protectedProfile)
            await VerifyIdentityAsync(new IdentityChallenge(NewId("vault"), protectedProfile.DisplayName,
                "local-admin", ["vault." + action], 0, false, null, protectedProfile.Environment, null), ct);
        else if (Security.VerifyEdits)
            await VerifyOperatorAsync($"{T("Změna v trezoru")} · " + action, ct);
    }

    private static SecretMetadata Changed(SecretMetadata metadata, string action, DateTimeOffset now) =>
        metadata with
        {
            Revision = Guid.NewGuid().ToString("N"),
            History = (metadata.History ?? []).Append(new VaultChange(now, action, "local-admin")).TakeLast(20).ToArray()
        };

    private void StartChange(string reference)
    {
        lock (_gate)
        {
            _rotating = reference;
            InvalidateLocked(p => Uses(p, reference));
        }
    }

    private void FinishChange()
    {
        lock (_gate)
        {
            if (_rotating is { } reference)
                foreach (var r in _resources.List().Where(p => Uses(p, reference)))
                    _credentialVersions[r.Id] = CredentialRevision(r) + 1;
            _rotating = null;
        }
        _editing.Release();
    }

    public async Task<SimpleStatusOutput> ManageVaultAsync(VaultAction input, CancellationToken ct)
    {
        if (_secrets is not IManagedSecretStore store || input.Action is not ("check" or "verify" or "disable" or "enable" or "delete" or "remote-revoke" or "remote-cancel")
            || string.IsNullOrEmpty(input.Revision) || input.Reference.StartsWith("local/", StringComparison.OrdinalIgnoreCase))
            throw new BrokerException("invalid_action", "Unknown vault operation.");
        await _editing.WaitAsync(ct);
        try
        {
            var current = await store.GetMetadataAsync(input.Reference, ct);
            if (current == null || current.Kind == "generated")
                throw new BrokerException("secret_not_found", "Missing credential.");
            if (input.Action is "remote-revoke" or "remote-cancel")
                return await QueueRevocationAsync(store, current, input, ct);
            if (current.Revocation is { Completed: false } || current.Revocation != null && input.Action == "enable")
                throw new BrokerException("revocation_pending", "Check remote revocation status.");
            await AuthorizeVaultAsync(input.Reference, input.Revision, current, input.Action, ct);
            if (input.Action is "check" or "verify")
            {
                if (current.Disabled || current.ExpiresAt <= UtcNow())
                    throw new BrokerException("credential_unavailable", "Disabled or expired.");
                var provider = input.Action == "verify"
                    ? (await VaultAsync(ct)).Single(v => v.Reference == current.Reference).Provider : null;
                if (input.Action == "verify" && provider == null)
                    throw new BrokerException("provider_unsupported", "No approved endpoint.");
                var value = await store.ResolveAsync(current.Reference, ct);
                if (current.Kind.StartsWith(TypedCredentials.Prefix, StringComparison.Ordinal))
                {
                    var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(value) ?? throw TypedCredentials.Mismatch();
                    TypedCredentials.Encode(new(current.Reference, current.Kind[TypedCredentials.Prefix.Length..], fields, current.OwnerProject), out var expiry);
                    if (expiry <= UtcNow()) throw new BrokerException("credential_expired", "Expired credential.");
                    if (provider != null)
                        await ProviderCheck.VerifyAsync(provider, fields.GetValueOrDefault("token") ?? fields["accessToken"], ct);
                }
                else if (string.IsNullOrWhiteSpace(value)) throw TypedCredentials.Mismatch();
            }
            else
            {
                if (input.Action != "delete" && current.Disabled == (input.Action == "disable"))
                    throw new BrokerException("stale_vault", "Status already changed.");
                StartChange(input.Reference);
                if (input.Action == "delete") await store.DeleteAsync(input.Reference, ct);
                else await store.UpdateMetadataAsync(Changed(current with { Disabled = !current.Disabled }, input.Action, UtcNow()), ct);
            }
            await AuditAsync("vault." + input.Action, "local-admin", current.OwnerProject, null, null, null, null, null,
                "completed", new Dictionary<string, string?> { ["secretReference"] = current.Reference }, CancellationToken.None);
            return new(true, input.Action);
        }
        finally { FinishChange(); }
    }
}
