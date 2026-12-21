using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.BrokerHost;

public sealed partial class AdminSettings(string path, string auditPath)
{
    private readonly bool _enabled = Environment.GetEnvironmentVariable("CB_EDIT_REGISTRY") == "1";
    private readonly SemaphoreSlim _writer = new(1, 1);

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
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (document.Revision != Read().Revision)
                throw new BrokerException("stale_registry", "Reload the current registry before editing.");
            await File.WriteAllTextAsync(stage, document.Json, ct);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var next = new JsonResourceRegistry(stage);
            await runtime.AuthorizeRegistryEditAsync(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(document.Json))), ct);
            await runtime.ReplaceRegistryAsync(next, () =>
            {
                if (document.Revision != Read().Revision)
                    throw new BrokerException("stale_registry", "Registry changed during validation.");
                File.Replace(stage, path, path + ".previous");
            }, ct);
            return new(true, "saved");
        }
        finally
        {
            _writer.Release();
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
