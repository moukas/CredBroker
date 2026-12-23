using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.BrokerHost;

public sealed partial class AdminSettings(string path, string auditPath)
{
    private readonly bool _enabled = Environment.GetEnvironmentVariable("CB_EDIT_REGISTRY") == "1";
    private readonly SemaphoreSlim _writer = new(1, 1);

    public bool Enabled => _enabled;

    public RegistryDocument Read()
    {
        if (!_enabled) return new("", "");
        return Current();
    }

    private RegistryDocument Current()
    {
        var text = File.ReadAllText(path);
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))), text);
    }

    public async Task<SimpleStatusOutput> SaveAsync(BrokerRuntime runtime, RegistryDocument document, CancellationToken ct)
    {
        if (!_enabled || document.Json.Length > 256000)
            throw new BrokerException("editing_disabled", "Check the registry size and local editing setting.");
        await _writer.WaitAsync(ct);
        try { return await CommitAsync(runtime, document, false, ct); }
        finally { _writer.Release(); }
    }

    // Only public profile metadata is editable without the advanced command editor.
    public async Task<SimpleStatusOutput> EditAsync(BrokerRuntime runtime, VaultProfileEdit input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 160 || input.Name.Any(char.IsControl) ||
            input.Permissions.Length > 20 || input.Permissions.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 100 || p.Any(char.IsControl)) ||
            !Enum.IsDefined(input.ApprovalMode)) throw InvalidAccess();
        await _writer.WaitAsync(ct);
        try
        {
            var current = Current();
            var registry = new JsonResourceRegistry(path);
            var resource = registry.Find(input.Id);
            if (resource == null || !runtime.MatchesRegistry(registry) ||
                !runtime.ListResources().Any(p => p.Id == resource.Id && p.Version == input.Version))
                throw new BrokerException("stale_registry", "Reload the registry.");
            var service = resource.ServerId ?? resource.Id.Split('/')[0];
            if (registry.List().Any(p => p.Id != resource.Id && p.Environment == resource.Environment &&
                service.Equals(p.ServerId ?? p.Id.Split('/')[0], StringComparison.OrdinalIgnoreCase) &&
                p.DisplayName.Equals(input.Name, StringComparison.OrdinalIgnoreCase)))
                throw new BrokerException("duplicate_access", "Duplicate profile name.");
            var endpoint = input.Endpoint;
            if (endpoint != null && !endpoint.Contains("://")) endpoint = "https://" + endpoint;
            if (endpoint != null && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var url) || url.Host.Length == 0 ||
                url.UserInfo.Length > 0 || url.Fragment.Length > 0 || url.Query.Length > 0 || endpoint.Length > 512 ||
                endpoint.Any(char.IsWhiteSpace))) throw InvalidAccess();
            var updated = resource with { DisplayName = input.Name.Trim(), Endpoint = endpoint, Purpose = input.Purpose,
                Permissions = input.Permissions, Aliases = input.Aliases, ApprovalMode = input.ApprovalMode };
            if (DefaultPolicyEngine.EffectiveMode(updated) != input.ApprovalMode) throw InvalidAccess();
            var json = JsonNode.Parse(current.Json)!.AsArray();
            var index = registry.List().ToList().IndexOf(resource);
            var obj = json[index]!.AsObject();
            var replacement = JsonSerializer.SerializeToNode(updated, BrokerJson.Options)!.AsObject();
            foreach (var key in new[] { "displayName", "endpoint", "purpose", "permissions", "aliases", "approvalMode" })
            {
                var old = obj.Select(kv => kv.Key).FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? key;
                obj[old] = replacement[key]?.DeepClone();
            }
            var doc = new RegistryDocument(current.Revision, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            var sensitive = resource.Endpoint != endpoint || DefaultPolicyEngine.EffectiveMode(resource) != input.ApprovalMode;
            return await CommitAsync(runtime, doc, !_enabled && sensitive, ct, resource.Id);
        }
        finally { _writer.Release(); }
    }

    private async Task<SimpleStatusOutput> CommitAsync(BrokerRuntime runtime, RegistryDocument document,
        bool requireIdentity, CancellationToken ct, string? resourceId = null)
    {
        if (document.Json.Length > 256000) throw InvalidAccess();
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (document.Revision != Current().Revision)
                throw new BrokerException("stale_registry", "Reload the current registry before editing.");
            await File.WriteAllTextAsync(stage, document.Json, ct);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var next = new JsonResourceRegistry(stage);
            // Endpoint edits and newly linked credentials change where a secret is sent.
            requireIdentity |= next.List().Any(r => r.Api != null || r.Ssh != null) ||
                new JsonResourceRegistry(path).List().Any(r => r.Api != null || r.Ssh != null);
            var securityRevision = runtime.Security.Revision;
            await runtime.AuthorizeRegistryEditAsync(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(document.Json))), ct, requireIdentity);
            await runtime.ReplaceRegistryAsync(next, () =>
            {
                if (document.Revision != Current().Revision)
                    throw new BrokerException("stale_registry", "Registry changed during validation.");
                File.Replace(stage, path, path + ".previous");
            }, ct, resourceId, securityRevision);
            return new(true, "saved");
        }
        finally
        {
            File.Delete(stage);
        }
    }

    public AuditSummary[] Recent()
    {
        if (!File.Exists(auditPath)) return [];
        using var file = new FileStream(auditPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        file.Position = Math.Max(0, file.Length - 65536);
        using var reader = new StreamReader(file);
        if (file.Position > 0) reader.ReadLine();
        var rows = new List<AuditSummary>();
        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize<AuditSummary>(line, BrokerJson.Options) is { } row) rows.Add(row);
            }
            catch (JsonException) { /* A concurrent append can leave a partial last line. */ }
        }
        return rows.TakeLast(25).Reverse().ToArray();
    }
}
