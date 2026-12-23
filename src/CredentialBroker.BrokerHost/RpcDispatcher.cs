using static CredentialBroker.Contracts.UiLanguage;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.BrokerHost;

public sealed class RpcDispatcher
{
    private readonly BackupService? _backups;
    private readonly Action<SecurityPreferences>? _saveSecurity;
    private readonly AdminSettings? _settings;
    private readonly BrokerRuntime _runtime;
    private readonly BrokerHostInfo _hostInfo;
    private readonly ClientPairingStore _clients;
    private readonly AdminTokenAuthenticator _adminAuth;

    public RpcDispatcher(
        BrokerRuntime runtime,
        BrokerHostInfo hostInfo,
        ClientPairingStore clients,
        AdminTokenAuthenticator adminAuth, AdminSettings? settings = null, Action<SecurityPreferences>? saveSecurity = null, BackupService? backups = null)
    {
        _settings = settings;
        _backups = backups;
        _saveSecurity = saveSecurity;
        _runtime = runtime;
        _hostInfo = hostInfo;
        _clients = clients;
        _adminAuth = adminAuth;
    }

    public Task<object?> HandlePublicAsync(RpcRequest request, CancellationToken cancellationToken)
    {
        if (request.Method == "host.thread.open")
            return Task.FromResult<object?>(_clients.OpenThread(request.PrincipalId, request.ClientToken,
                Deserialize<HostThreadInput>(request.Payload)));
        if (request.Method is "claude.prepare" or "claude.consume")
            return Task.FromResult<object?>(_clients.ClaudeContext(request.PrincipalId, request.ClientToken,
                Deserialize<ClaudeCall>(request.Payload), request.Method == "claude.prepare"));
        if (request.Method == "codex.thread.open")
            return Task.FromResult<object?>(_clients.OpenCodexThread(request.PrincipalId, request.ClientToken,
                Deserialize<CodexThreadInput>(request.Payload)));
        string? conversation = null;
        if (request.Method != "health")
        {
            var identity = _clients.Resolve(request.PrincipalId, request.ClientToken);
            request = request with { PrincipalId = identity.Principal };
            conversation = identity.Conversation;
        }

        var client = request.PrincipalId.Split("|client:").Last().Split("|scope:")[0];
        return request.Method switch
        {
            "env.suggest" => Task.FromResult<object?>(DotEnvSource.Suggestions(client)),
            "credential.propose" => Box(_runtime.ProposeAsync(request.PrincipalId,
                Deserialize<CredentialProposal>(request.Payload), DotEnvSource.Enabled(client), cancellationToken)),
            "credential.change.status" => Task.FromResult<object?>(_runtime.ChangeStatus(request.PrincipalId,
                Deserialize<AccessStatusInput>(request.Payload).Id)),
            "health" => Task.FromResult<object?>(new
            {
                status = "ok",
                version = _hostInfo.Version,
                platform = _hostInfo.Platform,
                profile = _hostInfo.SecurityProfile
            }),
            "resources.list" => Box(_runtime.DiscoverAsync(request.PrincipalId, cancellationToken)),
            "access.list" => Task.FromResult<object?>(_runtime.Inventory(request.PrincipalId)),
            "session.open" => Box(_runtime.OpenSessionAsync(
                request.PrincipalId,
                Deserialize<OpenSessionInput>(request.Payload),
                cancellationToken, conversation)),
            "access.request" => Box(_runtime.RequestAccessAsync(
                request.PrincipalId,
                Deserialize<AccessRequestInput>(request.Payload),
                cancellationToken)),
            "access.status" => Task.FromResult<object?>(_runtime.GetAccessStatus(
                request.PrincipalId,
                Deserialize<AccessStatusInput>(request.Payload))),
            "ssh.agent" => Box(_runtime.StartAgentAsync(request.PrincipalId,
                Deserialize<SshExecuteInput>(request.Payload), cancellationToken)),
            "ssh.execute" => Box(_runtime.ExecuteSshAsync(request.PrincipalId,
                Deserialize<SshExecuteInput>(request.Payload), cancellationToken)),
            "api.execute" => Box(_runtime.ExecuteApiAsync(request.PrincipalId,
                Deserialize<ApiExecuteInput>(request.Payload), cancellationToken)),
            "process.run" => Box(_runtime.RunProcessAsync(
                request.PrincipalId,
                Deserialize<ProcessRunInput>(request.Payload),
                cancellationToken)),
            "execution.status" => Task.FromResult<object?>(_runtime.GetExecutionStatus(
                request.PrincipalId,
                Deserialize<ExecutionStatusInput>(request.Payload))),
            "secret.generate" => Box(_runtime.GenerateSecretAsync(
                request.PrincipalId,
                Deserialize<SecretGenerateInput>(request.Payload),
                cancellationToken)),
            "access.release" => Box(_runtime.ReleaseGrantAsync(
                request.PrincipalId,
                Deserialize<ReleaseGrantInput>(request.Payload),
                cancellationToken)),
            "session.close" => Box(_runtime.CloseSessionAsync(
                request.PrincipalId,
                Deserialize<CloseSessionInput>(request.Payload),
                cancellationToken)),
            _ => throw new BrokerException("method_not_found", $"Unknown public method '{request.Method}'.")
        };
    }

    public Task<object?> HandleAdminAsync(RpcRequest request, CancellationToken cancellationToken)
    {
        _adminAuth.Authenticate(request.AdminToken);
        UiLanguage.Refresh();
        if (request.Method is "admin.client.pair" or "admin.conversation.bind" && _runtime.Security.VerifyPairing)
            return PairVerifiedAsync(request, cancellationToken);
        return request.Method switch
        {
            "admin.backup.status" when _backups != null => Box(_backups.Status(cancellationToken)),
            "admin.backup.execute" when _backups != null => Box(_backups.Execute(
                Deserialize<BackupRequest>(request.Payload), cancellationToken)),
            "admin.security" => Box(SecurityFile.Status(_runtime.Security, cancellationToken)),
            "admin.security.save" when _saveSecurity != null => Box(_runtime.SetSecurityAsync(
                Deserialize<SecurityPreferences>(request.Payload), _saveSecurity, cancellationToken)),
            "admin.security.test" => VerifyOperatorAsync(T("Zkouška ověření identity"), cancellationToken),
            "admin.security.unlock" => VerifyOperatorAsync(T("Odemknout správu"), cancellationToken),
            "admin.health" => Task.FromResult<object?>(new
            {
                status = "ok",
                version = _hostInfo.Version,
                platform = _hostInfo.Platform,
                profile = _hostInfo.SecurityProfile,
                keyProtector = _hostInfo.KeyProtector,
                publicIpc = _hostInfo.PublicEndpoint.ToString(),
                adminIpc = _hostInfo.AdminEndpoint.ToString(),
                warning = "prototype admin plane; public clients require pairing, but the admin endpoint remains accessible to trusted same-user processes"
            }),
            "admin.settings.enabled" when _settings != null => Task.FromResult<object?>(_settings.Enabled),
            "admin.settings" when _settings != null => Task.FromResult<object?>(_settings.Read()),
            "admin.audit" when _settings != null => Task.FromResult<object?>(_settings.Recent()),
            "admin.settings.save" when _settings != null => Box(_settings.SaveAsync(_runtime, Deserialize<RegistryDocument>(request.Payload), cancellationToken)),
            "admin.resources.list" => Task.FromResult<object?>(_runtime.ListResources()),
            "admin.vault.list" => Box(_runtime.VaultAsync(cancellationToken)),
            "admin.vault.edit" when _settings != null => Box(_settings.EditAsync(_runtime, Deserialize<VaultProfileEdit>(request.Payload), cancellationToken)),
            "admin.vault.manage" => Box(_runtime.ManageVaultAsync(Deserialize<VaultAction>(request.Payload), cancellationToken)),
            "admin.snapshot" => Task.FromResult<object?>(_runtime.Snapshot()),
            "admin.access.list" => Task.FromResult<object?>(_runtime.Inventory()),
            "admin.clients.list" => Task.FromResult<object?>(_clients.List()),
            "admin.conversation.bind" => Task.FromResult<object?>(_clients.Bind(request.PrincipalId, Deserialize<BindConversationInput>(request.Payload))),
            "admin.requests.pending" => Task.FromResult<object?>(_runtime.ListPendingRequests()),
            "admin.proposal.approve" when _settings != null => Box(_runtime.ApproveProposalAsync(
                Deserialize<ProposalApproval>(request.Payload),
                (input, origin, guard) => _settings.CreateAsync(_runtime, input, cancellationToken, origin, guard),
                DotEnvSource.Read, cancellationToken)),
            "admin.request.approve" => Box(_runtime.ApproveAsync(
                Deserialize<ApproveRequestInput>(request.Payload),
                cancellationToken)),
            "admin.request.deny" => Box(_runtime.DenyAsync(
                Deserialize<DenyRequestInput>(request.Payload),
                cancellationToken)),
            "admin.grant.revoke" => Box(_runtime.RevokeGrantAdminAsync(
                Deserialize<RevokeGrantInput>(request.Payload),
                cancellationToken)),
            "admin.client.pair" => Task.FromResult<object?>(_clients.Pair(
                request.PrincipalId,
                Deserialize<PairClientInput>(request.Payload))),
            "admin.client.revoke" => RevokeClientAsync(request.Payload, cancellationToken),
            "admin.access.create" when _settings != null => CreateAccessAsync(request.Payload, cancellationToken),
            "admin.credential.put" => Box(_runtime.PutCredentialAsync(
                Deserialize<CredentialPutInput>(request.Payload), cancellationToken)),
            "admin.secret.put" => Box(_runtime.PutSecretAsync(
                Deserialize<SecretPutInput>(request.Payload),
                cancellationToken)),
            _ => throw new BrokerException("method_not_found", $"Unknown admin method '{request.Method}'.")
        };
    }

    private async Task<object?> VerifyOperatorAsync(string reason, CancellationToken ct)
    {
        await _runtime.VerifyOperatorAsync(reason, ct);
        return new SimpleStatusOutput(true, "verified");
    }

    private async Task<object?> PairVerifiedAsync(RpcRequest request, CancellationToken ct)
    {
        if (request.Method == "admin.client.pair")
        {
            var input = Deserialize<PairClientInput>(request.Payload);
            var host = ThreadHosts.Display(input.CodexThreads ? "codex" : input.ThreadHost);
            await _runtime.VerifyOperatorAsync($"{T("Spárovat aplikaci")} · " + (host == "" ? "" : host + " · ") + input.ClientId, ct);
            return _clients.Pair(request.PrincipalId, input);
        }
        var bind = Deserialize<BindConversationInput>(request.Payload);
        await _runtime.VerifyOperatorAsync($"{T("Připojit konverzaci")} · " + bind.ClientId + " · " + bind.ConversationId, ct);
        return _clients.Bind(request.PrincipalId, bind);
    }

    private async Task<object?> CreateAccessAsync(JsonElement payload, CancellationToken ct)
    {
        var input = Deserialize<CreateAccessInput>(payload);
        if (!_clients.List().Any(c => c.ClientId == input.ClientId))
            throw new BrokerException("client_not_paired", "Select a paired client.");
        return await _settings!.CreateAsync(_runtime, input, ct);
    }

    private async Task<object?> RevokeClientAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        var principalId = _clients.Revoke(Deserialize<RevokeClientInput>(payload));
        return await _runtime.RevokeClientAsync(principalId, cancellationToken);
    }

    private static T Deserialize<T>(JsonElement payload) =>
        payload.Deserialize<T>(BrokerJson.Options)
        ?? throw new BrokerException("invalid_request", $"Invalid payload for {typeof(T).Name}.");

    private static async Task<object?> Box<T>(Task<T> task) => await task;
}
