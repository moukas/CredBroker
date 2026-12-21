using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    // Add only one new profile. Never rotate or revoke an existing credential on this path.
    public async Task AddProfileAsync(IResourceRegistry next, string id, CredentialPutInput input,
        Action commit, CancellationToken ct)
    {
        var encoded = TypedCredentials.Encode(input);
        await _editing.WaitAsync(ct);
        try
        {
            var profile = next.Find(id);
            if (profile?.ProcessProfile?.CredentialReference != input.Reference ||
                profile?.CredentialKind != input.CredentialKind || _resources.Find(id) != null ||
                next.List().Count != _resources.List().Count + 1 ||
                _resources.List().Any(r => next.Find(r.Id) is not { } other || VersionOf(other) != VersionOf(r) ||
                    r.ProcessProfile?.References().Contains(input.Reference) == true))
                throw new BrokerException("stale_registry", "Reload the registry before adding a profile.");

            var now = UtcNow();
            var metadata = new SecretMetadata(input.Reference, input.OwnerProject, null, now,
                input.TtlSeconds is int ttl ? now.AddSeconds(ttl) : null, TypedCredentials.Prefix + input.CredentialKind);
            await _secrets.PutIfAbsentAsync(metadata, encoded, ct);
            try
            {
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    commit();
                    _resources = next;
                }
            }
            catch
            {
                await _secrets.DeleteAsync(input.Reference, CancellationToken.None);
                throw;
            }
        }
        finally { _editing.Release(); }
        await AuditAsync("access.create", "local-admin", input.OwnerProject, id, null, null, null, null,
            "created", new Dictionary<string, string?> { ["kind"] = input.CredentialKind }, CancellationToken.None);
    }
}
