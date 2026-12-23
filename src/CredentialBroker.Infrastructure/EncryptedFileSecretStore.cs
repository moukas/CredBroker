using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.Infrastructure;

public sealed partial class EncryptedFileSecretStore : IManagedSecretStore
{
    private readonly string _vaultPath;
    private readonly string _masterKeyPath;
    private readonly string _masterKeyMetadataPath;
    private readonly string _legacyDpapiMasterKeyPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = BrokerJson.Options;
    private readonly IKeyProtector _keyProtector;
    private byte[]? _masterKey;

    public EncryptedFileSecretStore(string dataDirectory, IKeyProtector keyProtector)
    {
        Directory.CreateDirectory(dataDirectory);
        SetDirectoryPermissions(dataDirectory);
        _vaultPath = Path.Combine(dataDirectory, "vault.json");
        _masterKeyPath = Path.Combine(dataDirectory, "masterkey.wrap");
        _masterKeyMetadataPath = Path.Combine(dataDirectory, "masterkey.protector");
        _legacyDpapiMasterKeyPath = Path.Combine(dataDirectory, "masterkey.dpapi");
        _keyProtector = keyProtector;
    }

    public Task PutAsync(SecretMetadata metadata, string plaintext, CancellationToken cancellationToken = default) =>
        WriteAsync(metadata, plaintext, false, cancellationToken);

    public Task PutIfAbsentAsync(SecretMetadata metadata, string plaintext, CancellationToken cancellationToken = default) =>
        WriteAsync(metadata, plaintext, true, cancellationToken);

    private async Task WriteAsync(SecretMetadata metadata, string plaintext, bool createOnly, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var records = await LoadRecordsAsync(ct);
            if (createOnly && records.ContainsKey(metadata.Reference))
                throw new BrokerException("secret_exists", "Secret already exists.");
            var key = await GetMasterKeyAsync(ct);
            var bytes = Encoding.UTF8.GetBytes(plaintext);
            try { records[metadata.Reference] = Protect(metadata, bytes, key); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            await SaveRecordsAsync(records, ct);
        }
        finally { _gate.Release(); }
    }

    private VaultRecord Protect(SecretMetadata metadata, byte[] bytes, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[bytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(nonce, bytes, ciphertext, tag, JsonSerializer.SerializeToUtf8Bytes(metadata, _json));
        return new(metadata, Convert.ToBase64String(nonce), Convert.ToBase64String(ciphertext), Convert.ToBase64String(tag));
    }

    private byte[] Unprotect(VaultRecord record, byte[] key)
    {
        var ciphertext = Convert.FromBase64String(record.Ciphertext);
        var tag = Convert.FromBase64String(record.Tag);
        var bytes = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, tag.Length);
        aes.Decrypt(Convert.FromBase64String(record.Nonce), ciphertext, tag, bytes,
            JsonSerializer.SerializeToUtf8Bytes(record.Metadata, _json));
        return bytes;
    }

    public async Task<SecretMetadata[]> ListMetadataAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return (await LoadRecordsAsync(ct)).Values.Select(v => v.Metadata).ToArray(); }
        finally { _gate.Release(); }
    }

    // Metadata is authenticated along with the secret. Re-seal it without producing a plaintext string.
    public async Task UpdateMetadataAsync(SecretMetadata metadata, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var records = await LoadRecordsAsync(ct);
            if (!records.TryGetValue(metadata.Reference, out var current))
                throw new BrokerException("secret_not_found", "Missing credential.");
            var key = await GetMasterKeyAsync(ct);
            var bytes = Unprotect(current, key);
            try { records[metadata.Reference] = Protect(metadata, bytes, key); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            await SaveRecordsAsync(records, ct);
        }
        finally { _gate.Release(); }
    }

    public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
        ReadAsync(reference, null, cancellationToken);

    public Task<string> ResolvePendingRevocationAsync(string reference, string revision, CancellationToken ct) =>
        ReadAsync(reference, revision ?? throw new ArgumentNullException(nameof(revision)), ct);

    private async Task<string> ReadAsync(string reference, string? revision, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var records = await LoadRecordsAsync(cancellationToken);
            if (!records.TryGetValue(reference, out var record))
                throw new BrokerException("secret_not_found", $"Secret '{reference}' does not exist.");

            if (revision == null && record.Metadata.ExpiresAt is { } expires && expires <= DateTimeOffset.UtcNow)
                throw new BrokerException("secret_expired", $"Secret '{reference}' has expired in the broker.");

            if (revision != null && (record.Metadata.Revision != revision ||
                record.Metadata is not { Disabled: true, Revocation.Completed: false }))
                throw new BrokerException("stale_vault", "Revocation changed.");
            if (revision == null && record.Metadata.Disabled) throw new BrokerException("credential_disabled", "Credential disabled.");
            var plaintext = Unprotect(record, await GetMasterKeyAsync(cancellationToken));
            try
            {
                return Encoding.UTF8.GetString(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<SecretMetadata?> GetMetadataAsync(string reference, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var records = await LoadRecordsAsync(cancellationToken);
            return records.TryGetValue(reference, out var record) ? record.Metadata : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string reference, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var records = await LoadRecordsAsync(cancellationToken);
            if (records.Remove(reference))
                await SaveRecordsAsync(records, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<byte[]> GetMasterKeyAsync(CancellationToken cancellationToken)
    {
        if (_masterKey is not null)
            return _masterKey;

        if (File.Exists(_masterKeyPath))
        {
            await ValidateProtectorMetadataAsync(cancellationToken);
            var protectedBytes = await File.ReadAllBytesAsync(_masterKeyPath, cancellationToken);
            _masterKey = _keyProtector.Unprotect(protectedBytes);
            if (_masterKey.Length != 32)
                throw new CryptographicException("Invalid vault master key size.");
            return _masterKey;
        }

        if (OperatingSystem.IsWindows() && _keyProtector is DpapiKeyProtector && File.Exists(_legacyDpapiMasterKeyPath))
        {
            var legacyBytes = await File.ReadAllBytesAsync(_legacyDpapiMasterKeyPath, cancellationToken);
            _masterKey = _keyProtector.Unprotect(legacyBytes);
            if (_masterKey.Length != 32)
                throw new CryptographicException("Invalid legacy vault master key size.");

            var rewrapped = _keyProtector.Protect(_masterKey);
            await AtomicWriteAsync(_masterKeyPath, rewrapped, cancellationToken);
            await WriteProtectorMetadataAsync(cancellationToken);
            return _masterKey;
        }

        var key = RandomNumberGenerator.GetBytes(32);
        var wrapped = _keyProtector.Protect(key);
        await AtomicWriteAsync(_masterKeyPath, wrapped, cancellationToken);
        await WriteProtectorMetadataAsync(cancellationToken);
        _masterKey = key;
        return _masterKey;
    }


    private async Task ValidateProtectorMetadataAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_masterKeyMetadataPath))
            return; // Early v0.2 compatibility; unwrap remains the ultimate check.

        var recorded = (await File.ReadAllTextAsync(_masterKeyMetadataPath, cancellationToken)).Trim();
        if (!string.Equals(recorded, _keyProtector.Name, StringComparison.Ordinal))
        {
            throw new CryptographicException(
                $"Vault master key is protected by '{recorded}', but this broker selected '{_keyProtector.Name}'. " +
                "Select the original protector or perform an explicit vault migration/export.");
        }
    }

    private async Task WriteProtectorMetadataAsync(CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(_keyProtector.Name + "\n");
        await AtomicWriteAsync(_masterKeyMetadataPath, bytes, cancellationToken);
    }

    private async Task<Dictionary<string, VaultRecord>> LoadRecordsAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_vaultPath))
            return new Dictionary<string, VaultRecord>(StringComparer.Ordinal);

        await using var stream = File.Open(_vaultPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var records = await JsonSerializer.DeserializeAsync<Dictionary<string, VaultRecord>>(stream, _json, cancellationToken);
        return records is null
            ? new Dictionary<string, VaultRecord>(StringComparer.Ordinal)
            : new Dictionary<string, VaultRecord>(records, StringComparer.Ordinal);
    }

    private async Task SaveRecordsAsync(Dictionary<string, VaultRecord> records, CancellationToken cancellationToken)
    {
        var temp = _vaultPath + ".tmp";
        await using (var stream = File.Open(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, records, _json, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }

        File.Move(temp, _vaultPath, overwrite: true);
        SetFilePermissions(_vaultPath);
    }

    private static async Task AtomicWriteAsync(string path, byte[] bytes, CancellationToken cancellationToken)
    {
        var temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
        File.Move(temp, path, overwrite: true);
        SetFilePermissions(path);
    }

    private static void SetDirectoryPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static void SetFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
            return;
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private sealed record VaultRecord(
        SecretMetadata Metadata,
        string Nonce,
        string Ciphertext,
        string Tag);
}
