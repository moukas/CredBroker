using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CredentialBroker.Transport;

// Per-listener certificate, pinned by the local application. No system trust changes.
// Admin pins additionally require the launch secret so replacing a pin file is insufficient.
internal static class LocalTls
{
    internal static X509Certificate2 Create(LocalTransportEndpoint endpoint, string? admin)
    {
        if (!OperatingSystem.IsWindows())
        {
            using var ephemeral = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return Issue(endpoint, admin, ephemeral);
        }
        // Schannel needs a named user key. Never serialize its private part, even to a memory PFX.
        using var container = CngKey.Create(CngAlgorithm.ECDsaP256, "CredBroker-" + Guid.NewGuid().ToString("N"),
            new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing });
        try
        {
            using var signer = new ECDsaCng(container);
            return Issue(endpoint, admin, signer);
        }
        catch { container.Delete(); throw; }
    }

    internal static void DeleteKey(X509Certificate2 certificate)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = certificate.GetECDsaPrivateKey();
        if (key is ECDsaCng signer) signer.Key.Delete();
    }

    private static X509Certificate2 Issue(LocalTransportEndpoint endpoint, string? admin, ECDsa key)
    {
        var req = new CertificateRequest("CN=credbroker.invalid", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("credbroker.invalid");
        req.CertificateExtensions.Add(san.Build());
        var now = DateTimeOffset.UtcNow;
        var certificate = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        try
        {
            var pin = certificate.GetCertHash(HashAlgorithmName.SHA256);
            if (endpoint.IsAdmin) pin = [..pin, ..AuthenticatePin(pin, admin)];
            if (endpoint.PinPath is { } path)
            {
                var stage = path + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllBytes(stage, pin);
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    File.Move(stage, path, true);
                }
                finally { File.Delete(stage); }
            }
            else endpoint.LocalPin = pin;
            return certificate;
        }
        catch { certificate.Dispose(); throw; }
    }

    private static byte[] AuthenticatePin(byte[] pin, string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new AuthenticationException("Missing administrator authentication.");
        var secret = Encoding.UTF8.GetBytes(token);
        try { return HMACSHA256.HashData(secret, pin); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    internal static async Task<SslStream> Connect(Stream transport, LocalTransportEndpoint endpoint, string? admin, CancellationToken ct)
    {
        var pin = endpoint.PinPath is { } path ? await File.ReadAllBytesAsync(path, ct) : endpoint.LocalPin;
        if (pin == null || pin.Length != (endpoint.IsAdmin ? 64 : 32) ||
            endpoint.IsAdmin && !CryptographicOperations.FixedTimeEquals(pin.AsSpan(32), AuthenticatePin(pin[..32], admin)))
            throw new AuthenticationException("Local broker identity could not be verified.");
        var tls = new SslStream(transport, true, (_, certificate, _, errors) =>
            certificate is X509Certificate2 c && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
            c.NotBefore.ToUniversalTime() <= DateTime.UtcNow && DateTime.UtcNow < c.NotAfter.ToUniversalTime() &&
            CryptographicOperations.FixedTimeEquals(pin.AsSpan(0,32), c.GetCertHash(HashAlgorithmName.SHA256)));
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                TargetHost = "credbroker.invalid", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false, AllowTlsResume = false
            }, deadline.Token);
            return tls;
        }
        catch { await tls.DisposeAsync(); throw; }
    }
}
