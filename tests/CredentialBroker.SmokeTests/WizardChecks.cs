using System.Collections.Concurrent;
using CredentialBroker.BrokerHost;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.SmokeTests;

internal static class WizardChecks
{
    sealed class TrackingStore : ISecretStore
    {
        readonly MemorySecretStore inner = new();
        public readonly ConcurrentBag<string> Writes = [];
        public Action? OnInsert;

        public async Task PutAsync(SecretMetadata metadata, string plaintext, CancellationToken cancellationToken = default)
        {
            await inner.PutAsync(metadata, plaintext, cancellationToken);
            Writes.Add(metadata.Reference);
        }

        public async Task PutIfAbsentAsync(SecretMetadata metadata, string plaintext, CancellationToken cancellationToken = default)
        {
            await inner.PutIfAbsentAsync(metadata, plaintext, cancellationToken);
            OnInsert?.Invoke();
            Writes.Add(metadata.Reference);
        }

        public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
            inner.ResolveAsync(reference, cancellationToken);
        public Task<SecretMetadata?> GetMetadataAsync(string reference, CancellationToken cancellationToken = default) =>
            inner.GetMetadataAsync(reference, cancellationToken);
        public Task DeleteAsync(string reference, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(reference, cancellationToken);
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static async Task Reject(Func<Task> action, params string[] codes)
    {
        try { await action(); }
        catch (BrokerException e) when (codes.Length == 0 || codes.Contains(e.Code)) { return; }
        throw new InvalidOperationException("Expected the wizard to reject the input.");
    }

    public static async Task Run()
    {
        var oldSetting = Environment.GetEnvironmentVariable("CB_EDIT_REGISTRY");
        var home = Directory.CreateTempSubdirectory("cb-wizard-");
        try
        {
            Environment.SetEnvironmentVariable("CB_EDIT_REGISTRY", null);
            var path = Path.Combine(home.FullName, "resources.json");
            var audit = Path.Combine(home.FullName, "audit.jsonl");
            await File.WriteAllTextAsync(path, "[]");
            var store = new TrackingStore();
            var runtime = new BrokerRuntime(new JsonResourceRegistry(path), new DefaultPolicyEngine(),
                store, new CaptureProcessRunner(), new MemoryAuditSink());
            var settings = new AdminSettings(path, audit);
            const string token = "wizard-synthetic-secret-6274";
            var input = new CreateAccessInput("demo", "https://example.invalid", "Reader", BrokerEnvironment.Dev,
                ApprovalMode.Auto, ["process.run"], "agent-a", null, [], "Token", new() { ["token"] = token }, null);

            async Task<bool> TryCreate()
            {
                try { return (await settings.CreateAsync(runtime, input, default)).Success; }
                catch (BrokerException) { return false; }
            }

            var outcomes = await Task.WhenAll(TryCreate(), TryCreate());
            Check(outcomes.Count(x => x) == 1, "Concurrent duplicate profiles were not rejected.");
            Check(runtime.ListResources().Count == 1, "Duplicate profile reached the registry.");
            await Reject(() => settings.CreateAsync(runtime, input, default));

            var second = input with { DisplayName = "Writer", Fields = new() { ["token"] = "wizard-second-secret-6274" } };
            Check((await settings.CreateAsync(runtime, second, default)).Success, "Second profile was not created.");
            var resources = new JsonResourceRegistry(path).List();
            Check(resources.Count == 2, "Unexpected number of saved profiles.");
            var references = resources.Select(r => r.ProcessProfile?.CredentialReference).ToArray();
            Check(references.All(r => !string.IsNullOrWhiteSpace(r)) && references.Distinct().Count() == 2,
                "Profiles did not receive distinct credential references.");
            foreach (var reference in references)
                Check(await store.GetMetadataAsync(reference!) != null, "Profile credential was not stored.");
            var json = await File.ReadAllTextAsync(path);
            Check(!json.Contains(token, StringComparison.Ordinal) && !json.Contains("wizard-second-secret-6274", StringComparison.Ordinal),
                "A credential was written to the registry.");

            var writes = store.Writes.Count;
            await Reject(() => settings.CreateAsync(runtime, input with
                { DisplayName = "Production", Environment = BrokerEnvironment.Prod }, default));
            await Reject(() => settings.CreateAsync(runtime, input with
                { DisplayName = "Invalid", Fields = new() { ["wrong"] = "value" } }, default));
            Check(store.Writes.Count == writes && await File.ReadAllTextAsync(path) == json,
                "Invalid input changed the credential store or registry.");

            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
            await Reject(() => settings.CreateAsync(runtime, input with
                { DisplayName = "Custom", Executable = executable }, default), "identity_unavailable", "editing_disabled");
            Check(store.Writes.Count == writes && await File.ReadAllTextAsync(path) == json,
                "Unauthorized custom executable changed the credential store or registry.");

            Check(runtime.ListResources("peer|client:agent-b").Count == 0, "Other client saw the new access.");
            Check(runtime.ListResources("peer|client:agent-a").Count == 2, "Paired client cannot see profile.");
            // Simulate an external registry edit between vault insertion and atomic file replacement.
            store.OnInsert = () => File.AppendAllText(path, " ");
            await Reject(() => settings.CreateAsync(runtime, input with { DisplayName = "Racing" }, default), "stale_registry");
            var rolledBack = store.Writes.Except(references).Single()!;
            Check(await store.GetMetadataAsync(rolledBack) == null, "Orphaned secret after failed commit.");
            Check(runtime.ListResources().Count == 2 && await File.ReadAllTextAsync(path) == json + " ",
                "Failed commit overwrote a registry edit or exposed the profile.");

            store.OnInsert = null;
            var verifier = new SecurityChecks.Verifier(() => true);
            var guarded = new BrokerRuntime(new JsonResourceRegistry(path), new DefaultPolicyEngine(),
                store, new CaptureProcessRunner(), new MemoryAuditSink(), identityVerifier: verifier);
            var created = await settings.CreateAsync(guarded, input with { DisplayName = "Build",
                Connector = new("teamcity.builds.latest", "Build") }, default);
            var api = new JsonResourceRegistry(path).List().Single(p => p.Api != null);
            Check(created.Success && api.ProcessProfile == null && !api.CheckOnly &&
                api.AllowedDeliveries is [DeliveryMode.ApiConnector], "Wizard created incorrect connector.");
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            await settings.CreateAsync(guarded, input with { DisplayName = "Remote", Endpoint = "ssh://example.invalid:22",
                CredentialKind = "SshPrivateKey", Fields = new() { ["privateKey"] = rsa.ExportRSAPrivateKeyPem() },
                ApprovalMode = ApprovalMode.Identity,
                Ssh = new("demo", "SHA256:" + new string('A',43), "hostname") }, default);
            var ssh = new JsonResourceRegistry(path).List().Single(p => p.Ssh != null);
            Check(ssh.ProcessProfile == null && ssh.AllowedDeliveries is [DeliveryMode.SshBroker] &&
                verifier.Challenges.Count == 2, "Wizard skipped SSH verification or created a process.");
            var agent = input with { DisplayName = "Shared agent", Endpoint = "ssh://example.invalid:22",
                CredentialKind = "SshPrivateKey", Fields = new() { ["privateKey"] = rsa.ExportRSAPrivateKeyPem() },
                ApprovalMode = ApprovalMode.Identity, Ssh = new("demo", "SHA256:" + new string('A',43), null) };
            await settings.CreateAsync(guarded, agent, default);
            Check(new JsonResourceRegistry(path).List().Count(p => p.AllowedOperations is ["ssh.agent"] &&
                p.Ssh is { Command: null }) == 1, "Missing shared agent profile.");
            await Reject(() => settings.CreateAsync(guarded, agent with { Environment=BrokerEnvironment.ProdAdmin }, default));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CB_EDIT_REGISTRY", oldSetting);
            home.Delete(recursive: true);
        }
    }
}
