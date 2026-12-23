using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    private readonly Dictionary<string, CancellationTokenSource> _remoteCalls = new();

    private static string? OperationSummary(ResourceDefinition r) => r.Ssh is { } ssh
        ? $"{ssh.User} · {r.Endpoint} · {ssh.Command ?? "SHARED AGENT · SHELL / GIT / SCP"} · {ssh.Fingerprint}"
        : r.Api != null ? ApiProfiles.Summary(r) : Workload(r.ProcessProfile);

    private void EndGrantLocked(GrantRecord grant, GrantState state)
    {
        _grants[grant.Id] = grant with { State = state };
        if (_remoteCalls.TryGetValue(grant.Id, out var call)) _ = call.CancelAsync();
    }

    public async Task<SshExecuteOutput> ExecuteSshAsync(string principal, SshExecuteInput input, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        GrantRecord grant;
        ResourceDefinition resource;
        SessionRecord session;
        lock (_gate)
        {
            SweepStateLocked();
            grant = GetActiveGrantLocked(principal, input.GrantId);
            session = GetSessionLocked(principal, grant.SessionId);
            resource = CheckVersion(_requests[grant.RequestId]);
            ApiProfiles.Validate(resource);
            if (grant.Delivery != DeliveryMode.SshBroker || resource.Ssh == null ||
                grant.Operations is not ["ssh.exec"] || grant.IsConsent)
                throw new BrokerException("delivery_mismatch", "Expected a registered SSH operation.");
            if (!_consumedGrants.Add(grant.Id)) throw new BrokerException("grant_consumed", "Grant has already been used.");
            limit.CancelAfter(TimeSpan.FromSeconds(Math.Clamp((grant.ExpiresAt - UtcNow()).TotalSeconds, 0, 60)));
            _remoteCalls.Add(grant.Id, limit);
        }

        Task Log(string decision) => AuditAsync("ssh.execute", principal, session.Project, resource.Id,
            session.Id, grant.RequestId, grant.Id, null, decision,
            new Dictionary<string, string?> { ["profileVersion"] = VersionOf(resource) }, CancellationToken.None);
        try
        {
            await Log("started");
            var ssh = resource.Ssh;
            var metadata = await _secrets.GetMetadataAsync(ssh.CredentialReference, limit.Token);
            TypedCredentials.CheckMetadata(resource, metadata);
            var fields = JsonSerializer.Deserialize<Dictionary<string,string>>(
                await _secrets.ResolveAsync(ssh.CredentialReference, limit.Token))!;
            lock (_gate) GetActiveGrantLocked(principal, grant.Id);
            var uri = new Uri(resource.Endpoint!);
            var data = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Address = uri.Host + ":" + (uri.Port < 0 ? 22 : uri.Port),
                ssh.User, ssh.Fingerprint, ssh.Command, PrivateKey = fields["privateKey"],
                Passphrase = fields.GetValueOrDefault("passphrase")
            });
            SshExecuteOutput result;
            try { result = await RunSshHelper(data, limit.Token); }
            finally { CryptographicOperations.ZeroMemory(data); }
            lock (_gate) GetActiveGrantLocked(principal, grant.Id);
            await Log(result.ExitCode == 0 ? "completed" : "nonzero");
            return result with { Stdout = SecretRedactor.Redact(result.Stdout, fields.Values),
                Stderr = SecretRedactor.Redact(result.Stderr, fields.Values) };
        }
        catch (Exception ex)
        {
            await Log("failed");
            ct.ThrowIfCancellationRequested();
            if (ex is BrokerException) throw;
            throw new BrokerException("ssh_failed", "SSH operation failed or expired. Check server identity, key and command.");
        }
        finally { lock (_gate) _remoteCalls.Remove(grant.Id); }
    }

    private static async Task<SshExecuteOutput> RunSshHelper(byte[] data, CancellationToken ct)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "cb-ssh.exe" : "cb-ssh"))
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        info.Environment.Clear();
        if (OperatingSystem.IsWindows()) info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException();
        using var stop = ct.Register(() => { try { process.Kill(true); } catch { } });
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(data, ct);
            await process.StandardInput.BaseStream.FlushAsync(ct);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var result = await JsonSerializer.DeserializeAsync<SshExecuteOutput>(process.StandardOutput.BaseStream, cancellationToken: ct);
            await Task.WhenAll(errors, process.WaitForExitAsync(ct));
            if (result == null || process.ExitCode != 0) throw new IOException();
            return result;
        }
        finally { if (!process.HasExited) { try { process.Kill(true); } catch { } } }
    }
}
