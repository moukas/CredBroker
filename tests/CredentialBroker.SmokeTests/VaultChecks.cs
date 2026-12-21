using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.SmokeTests;

internal static class VaultChecks
{
    sealed class TestProtector : IKeyProtector
    {
        public string Name => "vault-check-test-only";
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray().Select(b => (byte)(b ^ 0x5a)).ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => Protect(protectedData);
    }

    sealed class Registry(params ResourceDefinition[] resources) : IResourceRegistry
    {
        public IReadOnlyList<ResourceDefinition> List() => resources;
        public ResourceDefinition? Find(string id) => resources.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (BrokerException) { return; }
        throw new InvalidOperationException("Expected the vault operation to be rejected.");
    }

    public static async Task Run()
    {
        var home = Directory.CreateTempSubdirectory("cb-vault-check-");
        try
        {
            const string primary = "vault/primary", expired = "vault/expired", unused = "vault/unused";
            const string secret = "vault-check-secret-9751", extraSecret = "vault-check-extra-9751";
            const string principal = "agent-a";
            ResourceDefinition Profile(string id, string reference) => new()
            {
                Id = id, DisplayName = id, Environment = BrokerEnvironment.Dev, CredentialKind = "Token",
                ApprovalMode = ApprovalMode.Auto, AllowedOperations = ["process.run"], AllowedDeliveries = [DeliveryMode.ProcessEnv],
                ProcessProfile = new ProcessProfileDefinition
                {
                    CredentialReference = reference,
                    Platforms = new Dictionary<string, ProcessLaunchDefinition> { ["default"] = new() { Executable = "unused" } }
                }
            };
            var activeProfile = Profile("demo/active", primary);
            var expiredProfile = Profile("demo/expired", expired);
            var registry = new Registry(activeProfile, expiredProfile);
            var directory = Path.Combine(home.FullName, "vault");
            EncryptedFileSecretStore OpenStore() => new(directory, new TestProtector());
            BrokerRuntime OpenBroker(EncryptedFileSecretStore store) => new(registry, new DefaultPolicyEngine(),
                store, new CaptureProcessRunner(), new MemoryAuditSink());

            var store = OpenStore();
            var broker = OpenBroker(store);
            await broker.PutCredentialAsync(new(primary, "Token", new() { ["token"] = secret }, "demo"));
            await broker.PutCredentialAsync(new(unused, "Token", new() { ["token"] = extraSecret }, "demo"));
            var now = DateTimeOffset.UtcNow;
            await store.PutAsync(new(expired, "demo", null, now.AddMinutes(-2), now.AddMinutes(-1), "credential:Token"),
                "vault-check-expired-9751");

            var session = await broker.OpenSessionAsync(principal, new("demo"));
            var generated = await broker.GenerateSecretAsync(principal, new(session.SessionId, "run", "temporary"));
            var items = await broker.VaultAsync(default);
            Check(items.All(i => i.Reference != generated.SecretReference), "Generated session secret appeared in the vault.");
            var item = items.Single(i => i.Reference == primary);
            Check(!item.Disabled && item.Kind.Contains("Token", StringComparison.OrdinalIgnoreCase) &&
                item.Profiles.Any(p => p.Id == activeProfile.Id), "Vault metadata omitted the credential or its profile.");
            Check(items.Single(i => i.Reference == expired).ExpiresAt <= now, "Expired credential has no expiry metadata.");
            var metadata = JsonSerializer.Serialize(items, BrokerJson.Options);
            var encrypted = await File.ReadAllTextAsync(Path.Combine(directory, "vault.json"));
            foreach (var value in new[] { secret, extraSecret, "vault-check-expired-9751" })
                Check(!metadata.Contains(value, StringComparison.Ordinal) && !encrypted.Contains(value, StringComparison.Ordinal),
                    "Plaintext appeared in vault metadata or encrypted storage.");

            Task<AccessRequestOutput> Request(BrokerRuntime current, string profile) =>
                current.RequestAccessAsync(principal, new(session.SessionId, profile, ["process.run"], 600, DeliveryMode.ProcessEnv));
            await Reject(() => Request(broker, expiredProfile.Id));
            var grant = (await Request(broker, activeProfile.Id)).GrantId!;
            Check((await broker.ManageVaultAsync(new(primary, item.Revision, "check"), default)).Success, "Credential check failed.");
            await Reject(() => broker.ManageVaultAsync(new(primary, item.Revision, "verify"), default));
            Check((item with { Profiles = [item.Profiles.Single() with { Endpoint = "https://github.com.evil.invalid" }] }).Provider == null,
                "Untrusted host passed verification allowlist.");
            Check((item with { Profiles = [item.Profiles.Single() with { Endpoint = "https://github.com/" }] }).Provider == "GitHub",
                "Provider selection failed.");
            Check((await broker.ManageVaultAsync(new(primary, item.Revision, "disable"), default)).Success, "Disable failed.");
            await Reject(() => broker.ManageVaultAsync(new(primary, item.Revision, "enable"), default));
            await Reject(() => Request(broker, activeProfile.Id));
            await Reject(() => broker.RunProcessAsync(principal, new(grant)));

            // Reopen the encrypted store and verify the disabled state survives a restart.
            var reopenedStore = OpenStore();
            var reopened = OpenBroker(reopenedStore);
            var disabled = (await reopened.VaultAsync(default)).Single(i => i.Reference == primary);
            Check(disabled.Disabled && disabled.Revision != item.Revision, "Disabled state or revision did not persist.");
            var reopenedSession = await reopened.OpenSessionAsync(principal, new("demo"));
            Task<AccessRequestOutput> ReopenedRequest() => reopened.RequestAccessAsync(principal,
                new(reopenedSession.SessionId, activeProfile.Id, ["process.run"], 600, DeliveryMode.ProcessEnv));
            await Reject(ReopenedRequest);
            Check((await reopened.DiscoverAsync(principal, default)).Single(p => p.Id == activeProfile.Id).CredentialStatus == "disabled",
                "MCP discovery omitted disabled state.");
            Check((await reopened.ManageVaultAsync(new(primary, disabled.Revision, "enable"), default)).Success, "Enable failed.");
            Check((await ReopenedRequest()).State == AccessRequestState.Approved, "Re-enabled credential was not usable.");
            Check((await reopenedStore.ResolveAsync(primary)).Contains(secret, StringComparison.Ordinal), "Credential did not survive reopen.");

            var enabled = (await reopened.VaultAsync(default)).Single(i => i.Reference == primary);
            var limit = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(17).ToUnixTimeSeconds());
            var claims = System.Buffers.Text.Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { exp = limit.ToUnixTimeSeconds() }));
            var jwt = "eyJhbGciOiJIUzI1NiJ9." + claims + ".synthetic";
            var replacement = new CredentialPutInput(primary, "Token", new() { ["token"] = jwt }, "demo", 3600, enabled.Revision);
            await reopened.PutCredentialAsync(replacement);
            await Reject(() => reopened.PutCredentialAsync(replacement));
            var changed = (await reopened.VaultAsync(default)).Single(i => i.Reference == primary);
            Check(changed.ExpiresAt == limit && changed.ExpirySource == "jwt" && changed.History.Last().Action == "replace",
                "JWT expiration or history incorrect.");
            Check((await reopened.DiscoverAsync(principal, default)).Single(p => p.Id == activeProfile.Id).CredentialExpiresAt == limit,
                "Discovery missed credential expiry.");
            await reopened.ManageVaultAsync(new(primary, changed.Revision, "delete"), default);
            await Reject(ReopenedRequest);
            var missing = (await reopened.VaultAsync(default)).Single(i => i.Reference == primary);
            Check(missing.Missing && missing.Profiles.Length == 1, "Deleted value lost its profile link.");
            await reopened.PutCredentialAsync(replacement with { ExpectedRevision = missing.Revision, OwnerProject = missing.Owner });
            Check((await ReopenedRequest()).State == AccessRequestState.Approved, "Cannot refill missing credential.");
            var unbound = (await reopened.VaultAsync(default)).Single(i => i.Reference == unused);
            Check(!unbound.Profiles.Any(), "Unbound credential unexpectedly has a profile.");
            Check((await reopened.ManageVaultAsync(new(unused, unbound.Revision, "delete"), default)).Success, "Delete failed.");
            await Reject(() => reopened.ManageVaultAsync(new(unused, unbound.Revision, "delete"), default));
            var final = OpenBroker(OpenStore());
            Check((await final.VaultAsync(default)).All(i => i.Reference != unused), "Deleted credential returned after restart.");
        }
        finally { home.Delete(recursive: true); }
    }
}
