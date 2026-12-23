using CredentialBroker.Contracts;
using System.Text.Json;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    // The job is sealed together with the original credential, so disabling access and
    // scheduling revocation share one durable write. Never place tokens in a sidecar.
    private async Task<SimpleStatusOutput> QueueRevocationAsync(IManagedSecretStore store, SecretMetadata current,
        VaultAction input, CancellationToken ct)
    {
        var item = (await VaultAsync(ct)).Single(v => v.Reference == current.Reference);
        var cancel = input.Action == "remote-cancel";
        if (input.Revision != item.Revision || (cancel ? current.Revocation is not { Completed: false }
            : item.RevocationEndpoint == null || current.Revocation != null ||
              current.Kind is not ("credential:OAuthRefresh" or "credential:OAuthTokens")))
            throw new BrokerException("stale_vault", "Check credential and remote revocation status.");
        var profile = cancel ? null : _resources.Find(item.Profiles.Single().Id)!;
        if (profile != null) ApiProfiles.Validate(profile);
        await VerifyIdentityAsync(new IdentityChallenge(NewId("revoke"), item.RevocationEndpoint ?? current.Reference,
            "local-admin", ["vault." + input.Action], 0, false, null, profile?.Environment ?? BrokerEnvironment.ProdAdmin, null), ct);
        StartChange(current.Reference);
        var now = UtcNow();
        var job = profile == null ? null : new RevocationJob(profile.Id, VersionOf(profile), 0, now);
        await store.UpdateMetadataAsync(Changed(current with { Disabled = true, Revocation = job }, input.Action, now), ct);
        await AuditAsync("vault." + input.Action, "local-admin", current.OwnerProject, profile?.Id,
            null, null, null, null, cancel ? "cancelled" : "queued", new Dictionary<string,string?>(), CancellationToken.None);
        return new(true, cancel ? "cancelled" : "queued");
    }

    public async Task RunRevocationsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await ProcessRevocationsAsync(ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine("Unable to process remote revocation queue. Retrying.");
            }
        }
    }

    public async Task ProcessRevocationsAsync(CancellationToken ct)
    {
        if (_secrets is not IManagedSecretStore store) return;
        var pending = (await store.ListMetadataAsync(ct)).Where(m =>
            m is { Disabled: true, Revocation.Completed: false } && m.Revocation.Due <= UtcNow());
        foreach (var item in pending)
        {
            await _editing.WaitAsync(ct);
            try
            {
                var current = await store.GetMetadataAsync(item.Reference, ct);
                if (current?.Revision != item.Revision || current is not { Disabled: true, Revision: { } revision,
                    Revocation: { Completed: false } job }) continue;
                var profile = _resources.Find(job.ResourceId);
                if (profile?.Api?.RevocationEndpoint == null || VersionOf(profile) != job.Version ||
                    profile.Api.CredentialReference != item.Reference || current.Kind != TypedCredentials.Prefix + profile.CredentialKind ||
                    _resources.List().Count(r => Uses(r, item.Reference)) != 1)
                    continue; // An edited destination never inherits an earlier authorization.
                ApiProfiles.Validate(profile);
                var value = await store.ResolvePendingRevocationAsync(current.Reference, revision, ct);
                var fields = JsonSerializer.Deserialize<Dictionary<string,string>>(value)!;
                using var form = new FormUrlEncodedContent(new Dictionary<string,string>
                {
                    ["token"] = fields["refreshToken"], ["token_type_hint"] = "refresh_token",
                    ["client_id"] = profile.Api.ClientId!
                });
                bool success;
                try
                {
                    using var response = await _apiClient.PostAsync(profile.Api.RevocationEndpoint, form, ct);
                    success = response.StatusCode == System.Net.HttpStatusCode.OK;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
                {
                    success = false;
                }
                var now = UtcNow();
                var next = job with { Completed = success, Attempts = job.Attempts + 1,
                    Due = now.AddSeconds(Math.Min(3600, 30 << Math.Min(job.Attempts, 7))) };
                var updated = current with { Revocation = next, Revision = Guid.NewGuid().ToString("N") };
                if (success) updated = Changed(updated, "remote-revoked", now);
                await store.UpdateMetadataAsync(updated, CancellationToken.None);
                await AuditAsync("vault.remote-revoke", "broker", current.OwnerProject, profile.Id, null, null,
                    null, null, success ? "confirmed" : "retry", new Dictionary<string,string?>(), CancellationToken.None);
            }
            finally { _editing.Release(); }
        }
    }
}
