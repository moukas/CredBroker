using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    private readonly Dictionary<string,Task> _agents = new();
    private bool _shuttingDown;

    public async Task<AgentEndpoint> StartAgentAsync(string principal, SshExecuteInput input, CancellationToken ct = default)
    {
        GrantRecord grant;
        SessionRecord session;
        ResourceDefinition resource;
        lock (_gate)
        {
            SweepStateLocked();
            grant = GetActiveGrantLocked(principal, input.GrantId);
            session = GetSessionLocked(principal, grant.SessionId);
            resource = CheckVersion(_requests[grant.RequestId]);
            ApiProfiles.Validate(resource);
            if (_shuttingDown || grant.Delivery != DeliveryMode.SshBroker || resource.Ssh is not { Command: null } ||
                grant.Operations is not ["ssh.agent"] || grant.IsConsent || resource.Environment == BrokerEnvironment.ProdAdmin)
                throw new BrokerException("delivery_mismatch", "A dedicated SSH agent profile is required.");
            if (!_consumedGrants.Add(grant.Id)) throw new BrokerException("grant_consumed", "Grant has already been used.");
        }

        Task Log(string decision) => AuditAsync("ssh.agent", principal, session.Project, resource.Id,
            session.Id, grant.RequestId, grant.Id, null, decision,
            new Dictionary<string,string?> { ["profileVersion"] = VersionOf(resource) }, CancellationToken.None);

        void EnsureActive()
        {
            lock (_gate)
            {
                if (_shuttingDown) throw new OperationCanceledException();
                GetActiveGrantLocked(principal, grant.Id);
                GetSessionLocked(principal, grant.SessionId);
                CheckVersion(_requests[grant.RequestId]);
            }
        }

        Task Check(bool signed)
        {
            EnsureActive();
            return signed ? Log("signed") : Task.CompletedTask;
        }

        var stop = new CancellationTokenSource();
        SharedAgentHost? host = null;
        try
        {
            var ssh = resource.Ssh;
            TypedCredentials.CheckMetadata(resource, await _secrets.GetMetadataAsync(ssh.CredentialReference, ct));
            var fields = JsonSerializer.Deserialize<Dictionary<string,string>>(
                await _secrets.ResolveAsync(ssh.CredentialReference, ct))!;
            EnsureActive();
            host = new SharedAgentHost(stop, Check);
            await host.OpenAsync(ssh, fields, ct);
            await Log("opened");
            lock (_gate)
            {
                EnsureActive();
                stop.CancelAfter(TimeSpan.FromSeconds(Math.Clamp((grant.ExpiresAt - UtcNow()).TotalSeconds, 0, 300)));
                _remoteCalls.Add(grant.Id, stop);
                _agents.Add(grant.Id, Task.Run(async () =>
                {
                    try { await host.ServeAsync(); }
                    catch (Exception) { stop.Cancel(); }
                    finally
                    {
                        lock (_gate)
                        {
                            _remoteCalls.Remove(grant.Id);
                            _agents.Remove(grant.Id);
                            if (_grants.TryGetValue(grant.Id, out var current) && current.State == GrantState.Active)
                                EndGrantLocked(current, GrantState.Revoked);
                        }
                        host.Dispose();
                        stop.Dispose();
                        try { await Log("closed"); } catch { Console.Error.WriteLine("SSH agent close audit failed."); }
                    }
                }));
                return new(host.Endpoint, grant.ExpiresAt);
            }
        }
        catch (Exception ex)
        {
            host?.Dispose();
            stop.Dispose();
            await Log("failed");
            ct.ThrowIfCancellationRequested();
            if (ex is BrokerException) throw;
            throw new BrokerException("agent_failed", "Unable to start the SSH agent. Check key format and local transport.");
        }
    }

    public Task StopAgentsAsync()
    {
        lock (_gate)
        {
            _shuttingDown = true;
            foreach (var id in _agents.Keys) _ = _remoteCalls[id].CancelAsync();
            return Task.WhenAll(_agents.Values.ToArray());
        }
    }
}
