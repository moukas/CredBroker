using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public static class TypedCredentials
{
    internal const string Prefix = "credential:";

    public static void ValidateProfile(ResourceDefinition resource)
    {
        if (resource.ProcessProfile is not { CredentialReference: { } reference } profile) return;
        if (CredentialCatalog.Find(resource.CredentialKind) == null ||
            string.IsNullOrWhiteSpace(reference) || reference.Any(char.IsControl) ||
            reference.StartsWith("local/", StringComparison.OrdinalIgnoreCase) ||
            profile.StaticSecretBindings.Count != 0 || profile.AllowedDynamicEnvironmentVariables.Count != 0 ||
            profile.ScriptMode != null && (profile.ScriptMode, resource.CredentialKind) is not
                (("Token", "Token") or ("Credential", "UsernamePassword")))
            throw new BrokerException("invalid_credential", "Check credential type, reference and delivery mode. Do not mix bindings.");
    }

    internal static void CheckMetadata(ResourceDefinition resource, SecretMetadata? metadata)
    {
        if (metadata?.Disabled == true)
            throw new BrokerException("credential_disabled", "Credential disabled.");
        if (resource.Api != null || resource.Ssh != null || resource.ProcessProfile?.CredentialReference != null)
        {
            if (metadata == null) throw new BrokerException("secret_not_found", "Import the profile credential before requesting access.");
            if (metadata.Kind != Prefix + resource.CredentialKind) throw Mismatch();
        }
        else if (metadata?.Kind.StartsWith(Prefix, StringComparison.Ordinal) == true) throw Mismatch();
    }

    internal static BrokerException Mismatch() =>
        new("credential_kind_mismatch", "The stored credential does not match the profile type.");

    private static BrokerException Invalid() =>
        new("invalid_credential", "Check the credential type, required fields, format and size.");

    private static void ImportKey(AsymmetricAlgorithm algorithm, ReadOnlySpan<char> pem, string label, string? password)
    {
        if (label == "ENCRYPTED PRIVATE KEY")
            algorithm.ImportFromEncryptedPem(pem, password ?? throw Invalid());
        else
            algorithm.ImportFromPem(pem);
    }

    // Unverified exp is only a local upper bound, never proof of identity or token validity.
    private static DateTimeOffset? JwtExpiry(string token)
    {
        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) token = token[7..];
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using var header = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[0]));
            if (header.RootElement.ValueKind != JsonValueKind.Object || !header.RootElement.TryGetProperty("alg", out _)) return null;
            using var claims = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1]));
            if (claims.RootElement.ValueKind == JsonValueKind.Object && claims.RootElement.TryGetProperty("exp", out var exp) &&
                exp.ValueKind == JsonValueKind.Number && exp.TryGetInt64(out var seconds))
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException) { }
        return null;
    }

    public static void ValidateStored(string reference, SecretMetadata metadata, byte[] value)
    {
        if (!metadata.Kind.StartsWith(Prefix, StringComparison.Ordinal)) throw Invalid();
        var fields = JsonSerializer.Deserialize<Dictionary<string,string>>(value) ?? throw Invalid();
        Encode(new CredentialPutInput(reference, metadata.Kind[Prefix.Length..], fields, metadata.OwnerProject));
    }

    internal static string Encode(CredentialPutInput input) => Encode(input, out _);

    internal static string Encode(CredentialPutInput input, out DateTimeOffset? expires)
    {
        expires = null;
        var spec = CredentialCatalog.Find(input.CredentialKind) ?? throw Invalid();
        var fields = input.Fields;
        if (fields == null || input.TtlSeconds is < 60 or > 2592000 ||
            fields.Keys.Any(k => !spec.Fields.Any(f => f.Name == k)) ||
            spec.Fields.Any(f => !f.Optional && string.IsNullOrWhiteSpace(fields.GetValueOrDefault(f.Name))) ||
            fields.Values.Any(v => string.IsNullOrEmpty(v) || v.Contains('\0')) ||
            fields.Values.Sum(v => (long)Encoding.UTF8.GetByteCount(v)) > 24576)
            throw Invalid();

        try
        {
            switch (spec.Kind)
            {
                case "Token":
                case "OAuthTokens":
                    expires = JwtExpiry(fields[spec.Kind == "Token" ? "token" : "accessToken"]);
                    break;
                case "ServiceAccountJson":
                    using (var json = JsonDocument.Parse(fields["json"], new JsonDocumentOptions { AllowDuplicateProperties = false }))
                        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.EnumerateObject().Any())
                            throw Invalid();
                    break;
                case "Pfx":
                    var bytes = Convert.FromBase64String(fields["pfxBase64"]);
                    try
                    {
                        using var cert = X509CertificateLoader.LoadPkcs12(bytes, fields.GetValueOrDefault("password"),
                            X509KeyStorageFlags.EphemeralKeySet);
                        expires = cert.NotAfter.ToUniversalTime();
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                    break;
                case "Pem":
                    var pem = fields["certificate"];
                    var key = fields.GetValueOrDefault("privateKey");
                    var password = fields.GetValueOrDefault("passphrase");
                    if (key == null && password != null) throw Invalid();
                    using (var cert = key == null ? X509Certificate2.CreateFromPem(pem)
                        : password == null ? X509Certificate2.CreateFromPem(pem, key)
                        : X509Certificate2.CreateFromEncryptedPem(pem, key, password))
                        expires = cert.NotAfter.ToUniversalTime();
                    break;
                case "SshPrivateKey":
                    var text = fields["privateKey"].AsSpan().Trim();
                    if (!PemEncoding.TryFind(text, out var block) || text[block.Location].Length != text.Length)
                        throw Invalid();
                    var label = text[block.Label].ToString();
                    if (label is not ("OPENSSH PRIVATE KEY" or "RSA PRIVATE KEY" or "EC PRIVATE KEY" or
                        "PRIVATE KEY" or "ENCRYPTED PRIVATE KEY")) throw Invalid();
                    var data = Convert.FromBase64String(text[block.Base64Data].ToString());
                    try
                    {
                        if (label == "OPENSSH PRIVATE KEY")
                        {
                            if (data.Length < 48 || !data.AsSpan().StartsWith("openssh-key-v1\0"u8)) throw Invalid();
                        }
                        else
                        {
                            using var rsa = RSA.Create();
                            try { ImportKey(rsa, text, label, fields.GetValueOrDefault("passphrase")); }
                            catch (Exception ex) when (ex is CryptographicException or ArgumentException)
                            {
                                using var ec = ECDsa.Create();
                                ImportKey(ec, text, label, fields.GetValueOrDefault("passphrase"));
                            }
                        }
                    }
                    finally { CryptographicOperations.ZeroMemory(data); }
                    break;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or
            ArgumentException or NotSupportedException)
        {
            throw Invalid();
        }
        return JsonSerializer.Serialize(fields);
    }
}
