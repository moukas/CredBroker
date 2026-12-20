using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.SmokeTests;

static class StorageChecks
{
    public static void Register(List<(string Name, Func<Task> Run)> tests)
    {
        tests.Add(("State snapshots survive reopen and reject invalid schemas and sizes", StateSnapshots));
        tests.Add(("Vault survives reopen, enforces expiry and rejects duplicate references", VaultLifecycle));
        tests.Add(("Vault authenticates metadata and rejects protector mismatch", VaultIntegrity));
        tests.Add(("Vault supports early snapshots without protector metadata", VaultCompatibility));
        tests.Add(("Client registry persists hashes and rejects corrupt registrations", ClientRegistry));
        tests.Add(("Broker home lock excludes concurrent owners and releases", InstanceLock));
        if (OperatingSystem.IsWindows())
            tests.Add(("Windows DPAPI protects and reopens vault keys", WindowsDpapi));
        tests.Add(("Headless passphrase vault survives restart and rejects a different passphrase", Headless));
    }

    private static async Task WithHome(Func<string, Task> test)
    {
        var home = Path.Combine(Path.GetTempPath(), "cb-storage-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try { await test(home); }
        finally { Directory.Delete(home, recursive: true); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static void CheckPrivate(string path, bool directory = false)
    {
        if (OperatingSystem.IsWindows()) return;
        var allowed = UnixFileMode.UserRead | UnixFileMode.UserWrite |
            (directory ? UnixFileMode.UserExecute : (UnixFileMode)0);
        Check((File.GetUnixFileMode(path) & ~allowed) == 0, "Unexpected permissions: " + path);
    }

    private static Task StateSnapshots() => WithHome(home =>
    {
        var store = new JsonBrokerStateStore(home);
        var empty = store.Load();
        Check(empty.SchemaVersion == 2 && empty.Sessions.Count == 0, "Invalid empty state.");
        var now = DateTimeOffset.UtcNow;
        var session = new SessionRecord("s1", "test-peer", "test-project", now, now.AddMinutes(5));
        var state = empty with { Sessions = new[] { session } };
        store.Save(state);
        var path = Path.Combine(home, "state", "broker-state.json");
        Check(new JsonBrokerStateStore(home).Load().Sessions.Single() == session, "Snapshot did not survive reopen.");
        Check(!File.Exists(path + ".tmp"), "Successful save left a temporary file.");
        CheckPrivate(Path.GetDirectoryName(path)!, directory: true);
        CheckPrivate(path);
        var original = File.ReadAllText(path);
        Throws<InvalidOperationException>(() => store.Save(state with { SchemaVersion = 999 }));
        Check(File.ReadAllText(path) == original, "Rejected save changed the snapshot.");
        var oversized = state with { IdempotencyIndex = new Dictionary<string, string> { ["large"] = new string('x', 17 * 1024 * 1024) } };
        Throws<IOException>(() => store.Save(oversized));
        Check(File.ReadAllText(path) == original, "Oversized save changed the snapshot.");
        File.WriteAllText(path, original.Replace("\"schemaVersion\":2", "\"schemaVersion\":999"));
        Check(File.ReadAllText(path) != original, "Schema version fixture did not change.");
        Throws<InvalidDataException>(() => store.Load());
        File.WriteAllText(path, "");
        Throws<InvalidDataException>(() => store.Load());
        using (var stream = File.Create(path)) stream.SetLength(16 * 1024 * 1024 + 1);
        Throws<InvalidDataException>(() => store.Load());
        File.WriteAllText(path, "{");
        Throws<JsonException>(() => store.Load());
        return Task.CompletedTask;
    });

    // Test-only reversible wrapper. Never used with actual credentials.
    private sealed class TestProtector(string name = "test-wrapper") : IKeyProtector
    {
        public string Name => name;
        public byte[] Protect(ReadOnlySpan<byte> plaintext) => plaintext.ToArray().Select(b => (byte)(b ^ 0x5a)).ToArray();
        public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => Protect(protectedData);
    }

    private static SecretMetadata Metadata(string reference, DateTimeOffset? expires = null) =>
        new(reference, "test-project", null, DateTimeOffset.UtcNow, expires, "test");

    private static Task VaultLifecycle() => WithHome(async home =>
    {
        var vault = new EncryptedFileSecretStore(home, new TestProtector());
        var metadata = Metadata("test/active");
        await vault.PutIfAbsentAsync(metadata, "synthetic-value");
        await ThrowsAsync<BrokerException>(() => vault.PutIfAbsentAsync(metadata, "replacement"));
        var reopened = new EncryptedFileSecretStore(home, new TestProtector());
        Check(await reopened.ResolveAsync(metadata.Reference) == "synthetic-value", "Vault changed on duplicate write.");
        await reopened.PutAsync(Metadata("test/expired", DateTimeOffset.UtcNow.AddMinutes(-1)), "expired-value");
        await ThrowsAsync<BrokerException>(() => reopened.ResolveAsync("test/expired"));
        var json = File.ReadAllText(Path.Combine(home, "vault.json"));
        Check(!json.Contains("synthetic-value", StringComparison.Ordinal) && !json.Contains("expired-value", StringComparison.Ordinal), "Vault contains plaintext.");
        foreach (var name in new[] { "vault.json", "masterkey.wrap", "masterkey.protector" })
        {
            CheckPrivate(Path.Combine(home, name));
            Check(!File.Exists(Path.Combine(home, name + ".tmp")), "Temporary file remained.");
        }
        CheckPrivate(home, directory: true);
        await reopened.DeleteAsync(metadata.Reference);
        Check(await reopened.GetMetadataAsync(metadata.Reference) is null, "Deleted metadata remains.");
        await ThrowsAsync<BrokerException>(() => reopened.ResolveAsync(metadata.Reference));
    });

    private static Task VaultIntegrity() => WithHome(async home =>
    {
        var vault = new EncryptedFileSecretStore(home, new TestProtector());
        await vault.PutAsync(Metadata("test/ref"), "synthetic-value");
        var wrong = new EncryptedFileSecretStore(home, new TestProtector("different-wrapper"));
        await ThrowsAsync<CryptographicException>(() => wrong.ResolveAsync("test/ref"));
        var path = Path.Combine(home, "vault.json");
        var root = JsonNode.Parse(File.ReadAllText(path))!;
        root["test/ref"]!["metadata"]!["ownerProject"] = "tampered-project";
        File.WriteAllText(path, root.ToJsonString());
        await ThrowsAsync<CryptographicException>(() => new EncryptedFileSecretStore(home, new TestProtector()).ResolveAsync("test/ref"));
    });

    private static Task VaultCompatibility() => WithHome(async home =>
    {
        var vault = new EncryptedFileSecretStore(home, new TestProtector());
        await vault.PutAsync(Metadata("test/legacy"), "synthetic-value");
        File.Delete(Path.Combine(home, "masterkey.protector"));
        Check(await new EncryptedFileSecretStore(home, new TestProtector()).ResolveAsync("test/legacy") == "synthetic-value", "Early vault could not be opened.");
    });

    private static Task ClientRegistry() => WithHome(home =>
    {
        const string principal = "test-peer|client:agent";
        var store = new ClientPairingStore(home);
        var paired = store.Pair(principal, new PairClientInput("agent"));
        var path = Path.Combine(home, "clients", "registry.json");
        Check(!File.ReadAllText(path).Contains(paired.ClientToken, StringComparison.Ordinal), "Registry stored bearer token.");
        CheckPrivate(path);
        CheckPrivate(Path.GetDirectoryName(path)!, directory: true);
        var reopened = new ClientPairingStore(home);
        reopened.Authenticate(principal, paired.ClientToken);
        Throws<BrokerException>(() => reopened.Authenticate("other-peer|client:agent", paired.ClientToken));
        Throws<BrokerException>(() => reopened.Authenticate(principal, "invalid"));
        File.WriteAllText(path, "{\"agent\":{\"peerIdentity\":\"test-peer\",\"tokenHash\":\"invalid\"}}");
        Throws<InvalidDataException>(() => new ClientPairingStore(home));
        return Task.CompletedTask;
    });

    private static Task InstanceLock() => WithHome(home =>
    {
        using (BrokerInstanceLock.Acquire(home))
        {
            Throws<InvalidOperationException>(() => BrokerInstanceLock.Acquire(home));
            CheckPrivate(Path.Combine(home, "broker.lock"));
        }
        using var reacquired = BrokerInstanceLock.Acquire(home);
        return Task.CompletedTask;
    });

    private static Task Headless() => WithHome(async home =>
    {
        var vault = Path.Combine(home, "vault");
        var path = Path.Combine(vault, "passphrase.salt");
        EncryptedFileSecretStore Open(string passphrase)
        {
            var previous = Environment.GetEnvironmentVariable("CB_KEY_PROTECTOR");
            var previousKey = Environment.GetEnvironmentVariable("CB_VAULT_PASSPHRASE");
            try
            {
                Environment.SetEnvironmentVariable("CB_KEY_PROTECTOR", "passphrase");
                Environment.SetEnvironmentVariable("CB_VAULT_PASSPHRASE", passphrase);
                return new(vault, PlatformKeyProtectorFactory.Create(home));
            }
            finally
            {
                Environment.SetEnvironmentVariable("CB_KEY_PROTECTOR", previous);
                Environment.SetEnvironmentVariable("CB_VAULT_PASSPHRASE", previousKey);
            }
        }
        var key = Guid.NewGuid().ToString("N");
        await Open(key).PutAsync(Metadata("test/headless"), "synthetic-value");
        Check(await Open(key).ResolveAsync("test/headless") == "synthetic-value", "Headless reopen failed.");
        await ThrowsAsync<CryptographicException>(() => Open("different-fixture-passphrase").ResolveAsync("test/headless"));
        CheckPrivate(path);
    });

    private static Task WindowsDpapi() => WithHome(async home =>
    {
        if (!OperatingSystem.IsWindows()) return;
        var protector = new DpapiKeyProtector();
        var data = Encoding.UTF8.GetBytes("synthetic-dpapi-test");
        var wrapped = protector.Protect(data);
        Check(!wrapped.SequenceEqual(data) && protector.Unprotect(wrapped).SequenceEqual(data), "DPAPI round trip failed.");
        var vault = new EncryptedFileSecretStore(home, protector);
        await vault.PutAsync(Metadata("test/dpapi"), "synthetic-value");
        Check(await new EncryptedFileSecretStore(home, new DpapiKeyProtector()).ResolveAsync("test/dpapi") == "synthetic-value", "DPAPI vault reopen failed.");
    });
}
