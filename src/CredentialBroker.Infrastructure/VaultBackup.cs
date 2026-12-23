using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.Infrastructure;

public sealed partial class EncryptedFileSecretStore
{
    private sealed record Entry(SecretMetadata Metadata, byte[] Value);
    private sealed record Archive(int Version, DateTimeOffset Created, ResourceDefinition[] Profiles,
        SecurityPreferences Security, Entry[] Entries);

    // Separate authenticated domain, never addressable by a credential reference.
    internal async Task<byte[]> BackupSettingsAsync(byte[] input, bool seal, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!seal && input.Length < 28) throw new CryptographicException();
            var key = await GetMasterKeyAsync(ct);
            using var aes = new AesGcm(key, 16);
            var result = new byte[seal ? input.Length + 28 : input.Length - 28];
            if (seal)
            {
                RandomNumberGenerator.Fill(result.AsSpan(0,12));
                aes.Encrypt(result.AsSpan(0,12), input, result.AsSpan(28), result.AsSpan(12,16), "CredBroker/backups/v1"u8);
            }
            else aes.Decrypt(input.AsSpan(0,12), input.AsSpan(28), input.AsSpan(12,16), result, "CredBroker/backups/v1"u8);
            return result;
        }
        finally { _gate.Release(); }
    }

    internal async Task<byte[]> SnapshotAsync(ResourceDefinition[] profiles, SecurityPreferences prefs, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        var entries = new List<Entry>();
        try
        {
            var records = await LoadRecordsAsync(ct);
            var key = await GetMasterKeyAsync(ct);
            foreach (var (reference, record) in records)
            {
                var m = record.Metadata;
                if (reference != m.Reference) throw new InvalidDataException();
                if (m.Kind == "generated" || m.SessionId != null || reference.StartsWith("local/", StringComparison.OrdinalIgnoreCase)) continue;
                entries.Add(new(m with { Revocation = null }, Unprotect(record, key)));
            }
            return JsonSerializer.SerializeToUtf8Bytes(new Archive(1, DateTimeOffset.UtcNow, profiles, prefs, entries.ToArray()), _json);
        }
        finally
        {
            foreach (var e in entries) CryptographicOperations.ZeroMemory(e.Value);
            _gate.Release();
        }
    }

    internal async Task<BackupResult> RecoverAsync(byte[] data, string digest, string? selection, bool commit, CancellationToken ct)
    {
        var archive = JsonSerializer.Deserialize<Archive>(data, _json) ?? throw new InvalidDataException();
        await _gate.WaitAsync(ct);
        try
        {
            if (archive.Version != 1 || archive.Profiles == null || !archive.Security.Valid() || archive.Entries.Length > 10000)
                throw new InvalidDataException();
            var items = archive.Entries.ToDictionary(e => e.Metadata.Reference, StringComparer.Ordinal);
            var records = await LoadRecordsAsync(ct);
            foreach (var (reference, entry) in items)
            {
                var m = entry.Metadata;
                if (m.SessionId != null || m.RunId != null || string.IsNullOrWhiteSpace(reference) || reference.Any(char.IsControl)
                    || reference.StartsWith("local/", StringComparison.OrdinalIgnoreCase) || !ThreadHosts.ValidId(m.OwnerProject)
                    || entry.Value.Length is 0 or > 262144) throw new InvalidDataException();
                if (m.Kind != "imported")
                {
                    if (!m.Kind.StartsWith("credential:", StringComparison.Ordinal)) throw new InvalidDataException();
                    TypedCredentials.ValidateStored(reference, m, entry.Value);
                }
            }
            if (!commit)
                return new("preview", Count: items.Count, Digest: digest, References: items.Keys.ToArray(),
                    Conflicts: items.Keys.Where(records.ContainsKey).ToArray(),
                    Profiles: JsonSerializer.Serialize(archive.Profiles, _json), Security: archive.Security);

            // Never replace live credentials or silently reactivate access.
            var chosen = string.IsNullOrEmpty(selection) ? items.Keys.Where(k => !records.ContainsKey(k)).ToArray()
                : selection.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (chosen.Length == 0 || chosen.Distinct(StringComparer.Ordinal).Count()!=chosen.Length || chosen.Any(k => records.ContainsKey(k) || !items.ContainsKey(k)))
                throw new BrokerException("backup_conflict", "No new credentials or unknown selection.");
            var key = await GetMasterKeyAsync(ct);
            foreach (var reference in chosen)
            {
                var entry = items[reference];
                var m = entry.Metadata with { Revocation = null, Disabled = true, Revision = Guid.NewGuid().ToString("N") };
                records.Add(reference, Protect(m, entry.Value, key));
            }
            ct.ThrowIfCancellationRequested();
            await SaveRecordsAsync(records, ct);
            return new("restore", Count: chosen.Length);
        }
        finally
        {
            _gate.Release();
            foreach (var entry in archive.Entries ?? []) if (entry?.Value != null) CryptographicOperations.ZeroMemory(entry.Value);
        }
    }
}
