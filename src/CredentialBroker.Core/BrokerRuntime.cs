using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    public event Action? PendingChanged;
    private volatile IResourceRegistry _resources;
    private readonly IPolicyEngine _policies;
    private readonly ISecretStore _secrets;
    private readonly IProcessRunner _processRunner;
    private readonly IAuditSink _audit;
    private readonly IBrokerStateStore? _stateStore;
    private readonly TimeProvider _time;

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionRecord> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AccessRequestRecord> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GrantRecord> _grants = new(StringComparer.Ordinal);
    private readonly HashSet<string> _consumedGrants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExecutionStateHolder> _executions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _idempotency = new(StringComparer.Ordinal);

    private static readonly Regex SafeSegment = new("^[A-Za-z0-9._-]{1,80}$", RegexOptions.Compiled);

    public BrokerRuntime(
        IResourceRegistry resources,
        IPolicyEngine policies,
        ISecretStore secrets,
        IProcessRunner processRunner,
        IAuditSink audit,
        TimeProvider? timeProvider = null,
        IBrokerStateStore? stateStore = null,
        IIdentityVerifier? identityVerifier = null, SecurityPreferences? security = null, HttpClient? apiClient = null, ExternalSources? externalSources = null)
    {
        _externalSources = externalSources ?? new(new());
        _apiClient = apiClient ?? DefaultApiClient;
        _security = security ?? new();
        if (!_security.Valid()) throw new InvalidDataException("Invalid security settings.");
        _identityVerifier = identityVerifier;
        _resources = resources;
        _policies = policies;
        _secrets = secrets;
        _processRunner = processRunner;
        _audit = audit;
        _time = timeProvider ?? TimeProvider.System;
        _stateStore = stateStore;
        if (_stateStore is not null)
            RestorePersistentState(_stateStore.Load());
    }

    public IReadOnlyList<ResourceView> ListResources(string? principalId = null)
    {
        return _resources.List().Where(r => Visible(r, principalId))
            .Select(r => new ResourceView(
                r.Id,
                r.DisplayName,
                r.Environment,
                r.AllowedOperations,
                r.AllowedDeliveries,
                Mode(r),
                r.ProcessProfile is { } profile && SupportsPlatform(profile) && CredentialCatalog.AllowsProcess(r.CredentialKind), r.ServerId ?? r.Id.Split('/')[0], r.Endpoint ?? "",
                r.ProfileId ?? r.Id, r.CredentialKind, r.Permissions,
                DeliveryFields(r)?.First().EnvironmentVariable ?? r.ProcessProfile?.StaticSecretBindings.Keys.FirstOrDefault() ??
                r.ProcessProfile?.AllowedDynamicEnvironmentVariables.FirstOrDefault(), VersionOf(r), r.ProcessProfile?.ScriptMode, r.MaxTtlSeconds, DeliveryFields(r),
                r.Aliases, r.Purpose, r.CheckOnly, RequiresMigration: r.ProcessProfile != null && !CredentialCatalog.AllowsProcess(r.CredentialKind)))
            .ToArray();
    }

    private static CredentialField[]? DeliveryFields(ResourceDefinition r) =>
        r.ProcessProfile?.CredentialReference == null || !CredentialCatalog.AllowsProcess(r.CredentialKind) ? null :
            CredentialCatalog.DeliveryFields(r.CredentialKind, r.ProcessProfile.ScriptMode);

    public async Task<OpenSessionOutput> OpenSessionAsync(
        string principalId,
        OpenSessionInput input,
        CancellationToken cancellationToken = default, string? verifiedConversationId = null)
    {
        ValidatePrincipal(principalId);
        ValidateSegment(input.Project, "project");
        if (input.ConversationId != null) ValidateSegment(input.ConversationId, "conversation");
        if (verifiedConversationId != null && input.ConversationId != null && input.ConversationId != verifiedConversationId)
            throw new BrokerException("conversation_mismatch", "The bound conversation differs from the requested ID.");

        var now = UtcNow();
        var ttl = Math.Clamp(input.TtlSeconds ?? 8 * 3600, 60, 24 * 3600);
        var session = new SessionRecord(
            NewId("ses"),
            principalId,
            input.Project,
            now,
            now.AddSeconds(ttl), verifiedConversationId ?? input.ConversationId, verifiedConversationId != null);

        lock (_gate)
        {
            _sessions.Add(session.Id, session);
            PersistStateLocked();
        }

        await AuditAsync("session.open", principalId, session.Project, null, session.Id, null, null, null,
            "opened", new Dictionary<string, string?> { ["expiresAt"] = session.ExpiresAt.ToString("O") }, cancellationToken);

        return new OpenSessionOutput(session.Id, session.ExpiresAt, session.VerifiedConversation);
    }

    public async Task<AccessRequestOutput> RequestAccessAsync(
        string principalId,
        AccessRequestInput input,
        CancellationToken cancellationToken = default)
    {
        SessionRecord session;
        ResourceDefinition resource;
        var policy = Security;
        long credentialRevision;

        lock (_gate)
        {
            session = GetSessionLocked(principalId, input.SessionId);
            resource = _resources.Find(input.ResourceId)
                ?? throw new BrokerException("resource_not_found", $"Unknown resource '{input.ResourceId}'.");
            credentialRevision = CredentialRevision(resource);
        }

        if (!Visible(resource, principalId))
            throw new BrokerException("resource_not_found", $"Unknown resource '{input.ResourceId}'.");
        if (resource.Environment == BrokerEnvironment.Prod && input.Reusable && !policy.AllowProdConversation)
            throw new BrokerException("single_use_only", "Production conversation grants are disabled.");
        if (resource.Environment == BrokerEnvironment.ProdAdmin && input.Reusable)
            throw new BrokerException("single_use_only", "Production administration requires a fresh identity check per use.");
        if (input.Reusable && (!session.VerifiedConversation || input.Delivery != DeliveryMode.ProcessEnv))
            throw new BrokerException("conversation_unverified", "Reusable access requires a dedicated conversation token and ProcessEnv.");
        if (input.Reusable && resource.ProcessProfile?.AllowAdditionalArguments == true)
            throw new BrokerException("variable_workload", "Reusable consent requires a fixed command.");
        var decision = _policies.Evaluate(resource, input);
        if (policy.Minimum(resource.Environment) != ApprovalMode.Auto)
            decision = decision with { RequiresApproval = true };
        if (!decision.Allowed)
        {
            await AuditAsync("access.request", principalId, session.Project, resource.Id, session.Id, null, null, null,
                "denied", new Dictionary<string, string?> { ["reason"] = decision.DenyReason }, cancellationToken);
            throw new BrokerException("access_denied", decision.DenyReason ?? "Access denied.");
        }

        var contentHash = ComputeRequestHash(principalId, input);
        if (!string.IsNullOrWhiteSpace(input.IdempotencyKey))
        {
            var idempotencyKey = ComputeIdempotencyKey(principalId, input.IdempotencyKey);
            lock (_gate)
            {
                if (_idempotency.TryGetValue(idempotencyKey, out var existingId) &&
                    _requests.TryGetValue(existingId, out var existing))
                {
                    if (!string.Equals(existing.ContentHash, contentHash, StringComparison.Ordinal))
                        throw new BrokerException("idempotency_conflict", "The idempotency key was already used for different request content.");

                    return ToAccessOutput(existing, FindGrantByRequestLocked(existing.Id), decision);
                }
            }
        }

        DateTimeOffset? credentialExpiry = null;
        if (resource.ProcessProfile != null || resource.Api != null || resource.Ssh != null)
        {
            ApiProfiles.Validate(resource);
            if (resource.Api?.ExternalSource != null) _externalSources.Require(resource);
            TypedCredentials.ValidateProfile(resource);
            foreach (var reference in resource.References())
            {
                var metadata = await _secrets.GetMetadataAsync(reference, cancellationToken);
                TypedCredentials.CheckMetadata(resource, metadata);
                if (metadata?.ExpiresAt is { } expiry && (credentialExpiry == null || credentialExpiry > expiry))
                    credentialExpiry = expiry;
            }
        }
        var now = UtcNow();
        if (credentialExpiry <= now) throw new BrokerException("credential_expired", "Credential expired.");
        var request = new AccessRequestRecord(
            NewId("req"),
            principalId,
            session.Id,
            session.Project,
            resource.Id,
            input.Operations.ToArray(),
            input.Delivery,
            input.Reason,
            decision.EffectiveTtlSeconds,
            contentHash,
            input.IdempotencyKey,
            decision.RequiresApproval ? AccessRequestState.Pending : AccessRequestState.Approved,
            now,
            decision.RequiresApproval ? null : now,
            decision.RequiresApproval ? null : "auto-policy", VersionOf(resource), input.Reusable, credentialExpiry);

        GrantRecord? grant = null;

        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(input.IdempotencyKey))
            {
                var idempotencyKey = ComputeIdempotencyKey(principalId, input.IdempotencyKey);
                if (_idempotency.TryGetValue(idempotencyKey, out var existingId) &&
                    _requests.TryGetValue(existingId, out var existing))
                {
                    if (!string.Equals(existing.ContentHash, contentHash, StringComparison.Ordinal))
                        throw new BrokerException("idempotency_conflict", "The idempotency key was already used for different request content.");

                    return ToAccessOutput(existing, FindGrantByRequestLocked(existing.Id), decision);
                }
            }

            GetSessionLocked(principalId, input.SessionId);
            CheckVersion(request);
            if (policy != Security || credentialRevision != CredentialRevision(resource))
                throw new BrokerException("profile_changed", "A credential changed during the request. Retry with the current profile.");
            _requests.Add(request.Id, request);
            if (!string.IsNullOrWhiteSpace(input.IdempotencyKey))
                _idempotency[ComputeIdempotencyKey(principalId, input.IdempotencyKey)] = request.Id;

            if (!decision.RequiresApproval)
            {
                grant = CreateGrantLocked(request, decision.EffectiveTtlSeconds, "auto-policy", decision.EnforcementMode);
            }
            PersistStateLocked();
        }

        if (decision.RequiresApproval) PendingChanged?.Invoke();
        await AuditAsync("access.request", principalId, session.Project, resource.Id, session.Id, request.Id, grant?.Id, null,
            decision.RequiresApproval ? "pending" : "approved",
            new Dictionary<string, string?>
            {
                ["environment"] = resource.Environment.ToString(),
                ["delivery"] = input.Delivery.ToString(),
                ["operations"] = string.Join(",", input.Operations),
                ["ttlSeconds"] = decision.EffectiveTtlSeconds.ToString()
            },
            cancellationToken);

        return new AccessRequestOutput(
            request.Id,
            request.State,
            grant?.Id,
            grant?.ExpiresAt,
            string.Join(",", input.Operations),
            decision.EnforcementMode,
            decision.RevocationGuarantee);
    }

    public object GetAccessStatus(string principalId, AccessStatusInput input)
    {
        lock (_gate)
        {
            SweepStateLocked();

            if (_requests.TryGetValue(input.Id, out var request))
            {
                EnsurePrincipal(principalId, request.PrincipalId);
                return request;
            }

            if (_grants.TryGetValue(input.Id, out var grant))
            {
                EnsurePrincipal(principalId, grant.PrincipalId);
                return grant;
            }
        }

        throw new BrokerException("not_found", $"No request or grant '{input.Id}'.");
    }

    public IReadOnlyList<PendingRequestView> ListPendingRequests()
    {
        lock (_gate)
        {
            SweepStateLocked();

            return _requests.Values
                .Where(r => r.State == AccessRequestState.Pending)
                .OrderBy(r => r.CreatedAt)
                .Select(r =>
                {
                    var resource = _resources.Find(r.ResourceId)!;
                    return new PendingRequestView(
                        r.Id,
                        r.PrincipalId,
                        r.Project,
                        r.ResourceId,
                        resource.DisplayName,
                        resource.Environment,
                        r.Operations,
                        r.Delivery,
                        r.Reason,
                        r.RequestedTtlSeconds,
                        r.CreatedAt, _sessions[r.SessionId].ConversationId, _sessions[r.SessionId].VerifiedConversation,
                        r.Reusable && (resource.Environment != BrokerEnvironment.Prod || Security.AllowProdConversation), resource.Endpoint, resource.ProfileId ?? resource.Id, r.ProfileVersion, resource.ProcessProfile?.ScriptMode,
                        OperationSummary(resource), resource.Permissions, r.SessionId,
                        r.CredentialExpiry < _sessions[r.SessionId].ExpiresAt ? r.CredentialExpiry : _sessions[r.SessionId].ExpiresAt, resource.CredentialKind,
                        DeliveryFields(resource)?.Select(f => f.EnvironmentVariable).ToArray() ??
                        resource.ProcessProfile?.StaticSecretBindings.Keys.Concat(resource.ProcessProfile.AllowedDynamicEnvironmentVariables).ToArray(),
                        Mode(resource) == ApprovalMode.Identity ? ApprovalMode.Identity : ApprovalMode.Manual);
                })
                .Concat(PendingProposalsLocked()).OrderBy(r => r.CreatedAt).ToArray();
        }
    }

    public async Task<GrantRecord> ApproveAsync(
        ApproveRequestInput input,
        CancellationToken cancellationToken = default)
    {
        AccessRequestRecord request;
        GrantRecord grant;
        IdentityChallenge? challenge = null;
        lock (_gate)
        {
            var pending = PendingApproval(input);
            request = pending.Request;
            var resource = pending.Resource;
            if (Mode(resource) == ApprovalMode.Identity)
                challenge = new(request.Id, resource.Id, request.PrincipalId, request.Operations.ToArray(),
                    pending.Ttl, input.Reusable, _sessions[request.SessionId].ConversationId, resource.Environment,
                    OperationSummary(resource));
        }

        // Do not block revocations or other clients while the user is verifying.
        if (challenge != null)
        {
            try { await VerifyIdentityAsync(challenge, cancellationToken); }
            catch (BrokerException ex)
            {
                await AuditAsync("access.verify", request.PrincipalId, request.Project, request.ResourceId,
                    request.SessionId, request.Id, null, null, ex.Code, new Dictionary<string, string?>(), cancellationToken);
                throw;
            }
        }

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = PendingApproval(input);
            if (pending.Request != request)
                throw new BrokerException("invalid_state", "Request changed during verification.");
            var ttl = pending.Ttl;
            var approved = request with
            {
                Reusable = input.Reusable,
                State = AccessRequestState.Approved,
                DecisionAt = UtcNow(),
                DecisionReason = $"approved by {input.Approver ?? "local-approver"}"
            };
            _requests[request.Id] = approved;
            request = approved;
            grant = CreateGrantLocked(request, ttl, input.Approver ?? "local-approver",
                request.Delivery == DeliveryMode.ProcessEnv ? "process-lifetime + broker grant" : "broker-mediated operation");
            PersistStateLocked();
        }

        PendingChanged?.Invoke();
        await AuditAsync("access.approve", request.PrincipalId, request.Project, request.ResourceId, request.SessionId,
            request.Id, grant.Id, null, "approved",
            new Dictionary<string, string?> { ["expiresAt"] = grant.ExpiresAt.ToString("O"), ["approver"] = input.Approver, ["verification"] = challenge == null ? "manual" : "identity" },
            cancellationToken);

        return grant;
    }

    public async Task<SimpleStatusOutput> DenyAsync(
        DenyRequestInput input,
        CancellationToken cancellationToken = default)
    {
        if (input.RequestId.StartsWith("chg_", StringComparison.Ordinal))
            return await DenyProposalAsync(input.RequestId, cancellationToken);
        AccessRequestRecord request;
        lock (_gate)
        {
            SweepStateLocked();

            if (!_requests.TryGetValue(input.RequestId, out request!))
                throw new BrokerException("request_not_found", $"Unknown request '{input.RequestId}'.");

            if (request.State != AccessRequestState.Pending)
                throw new BrokerException("invalid_state", $"Request is {request.State}, not pending.");

            request = request with
            {
                State = AccessRequestState.Denied,
                DecisionAt = UtcNow(),
                DecisionReason = input.Reason ?? $"denied by {input.Approver ?? "local-approver"}"
            };
            _requests[request.Id] = request;
            PersistStateLocked();
        }

        PendingChanged?.Invoke();
        await AuditAsync("access.deny", request.PrincipalId, request.Project, request.ResourceId, request.SessionId,
            request.Id, null, null, "denied",
            new Dictionary<string, string?> { ["reason"] = input.Reason, ["approver"] = input.Approver },
            cancellationToken);

        return new SimpleStatusOutput(true, "denied");
    }

    public async Task<ProcessRunOutput> RunProcessAsync(
        string principalId,
        ProcessRunInput input,
        CancellationToken cancellationToken = default)
    {
        GrantRecord grant;
        SessionRecord session;
        ResourceDefinition resource;
        string executionId = NewId("exe");

        lock (_gate)
        {
            SweepStateLocked();
            grant = GetActiveGrantLocked(principalId, input.ConsentId ?? input.GrantId);
            if (grant.IsConsent != (input.ConsentId != null) ||
                (input.ConsentId != null && !string.IsNullOrEmpty(input.GrantId)))
                throw new BrokerException("invalid_grant", "Specify exactly one grant_id or consent_id.");
            CheckVersion(_requests[grant.RequestId]);
            session = GetSessionLocked(principalId, grant.SessionId);
            resource = _resources.Find(grant.ResourceId)
                ?? throw new BrokerException("resource_not_found", $"Unknown resource '{grant.ResourceId}'.");

            if (!grant.Operations.Contains("process.run", StringComparer.OrdinalIgnoreCase))
                throw new BrokerException("operation_not_granted", "Grant does not include process.run.");

            if (grant.Delivery != DeliveryMode.ProcessEnv || !CredentialCatalog.AllowsProcess(resource.CredentialKind))
                throw new BrokerException("delivery_mismatch", "Grant is not for ProcessEnv.");

            if (resource.ProcessProfile is null)
                throw new BrokerException("not_implemented", "This resource has no process execution profile.");

            if (grant.IsConsent)
            {
                var key = input.ExecutionKey ?? "";
                ValidateSegment(key, "execution_key");
                var digest = Digest(input);
                if (_runs.TryGetValue((grant.Id, key), out var prior))
                {
                    if (prior.Digest != digest)
                        throw new BrokerException("idempotency_conflict", "Execution key already used with different arguments.");
                    return new(prior.Execution, _executions[prior.Execution].View.State);
                }
                _runs.Add((grant.Id, key), (digest, executionId));
                grant = grant with { Id = NewId("grt"), IsConsent = false, ParentConsentId = grant.Id, CreatedAt = UtcNow() };
                _grants.Add(grant.Id, grant);
            }

            // A process grant authorizes exactly one execution attempt. Claim it while holding
            // the same lock used to create the execution so concurrent callers cannot both win.
            if (!_consumedGrants.Add(grant.Id))
                throw new BrokerException("grant_consumed", "This process grant has already been used.");

            _executions[executionId] = new ExecutionStateHolder(
                new ExecutionRecordView(
                    executionId, grant.Id, resource.Id, ExecutionState.Starting, UtcNow(),
                    null, null, null, "", ""),
                new CancellationTokenSource());
        }

        _ = Task.Run(
            () => ExecuteProcessCoreAsync(principalId, session, grant, resource, executionId, input, cancellationToken),
            CancellationToken.None);

        return new ProcessRunOutput(executionId, ExecutionState.Starting);
    }

    public ExecutionRecordView GetExecutionStatus(string principalId, ExecutionStatusInput input)
    {
        lock (_gate)
        {
            if (!_executions.TryGetValue(input.ExecutionId, out var holder))
                throw new BrokerException("execution_not_found", $"Unknown execution '{input.ExecutionId}'.");

            var grant = _grants[holder.View.GrantId];
            EnsurePrincipal(principalId, grant.PrincipalId);
            return holder.View;
        }
    }

    public async Task<SecretGenerateOutput> GenerateSecretAsync(
        string principalId,
        SecretGenerateInput input,
        CancellationToken cancellationToken = default)
    {
        SessionRecord session;
        lock (_gate)
            session = GetSessionLocked(principalId, input.SessionId);

        ValidateSegment(input.RunId, "run_id");
        ValidateSegment(input.Name, "name");

        var ttl = Math.Clamp(input.TtlSeconds ?? 24 * 3600, 60, 7 * 24 * 3600);
        var now = UtcNow();
        var expires = now.AddSeconds(ttl);
        var reference = $"local/{session.Project}/{input.RunId}/{input.Name}";

        var bytes = RandomNumberGenerator.GetBytes(32);
        var secret = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        CryptographicOperations.ZeroMemory(bytes);

        var metadata = new SecretMetadata(reference, session.Project, input.RunId, now, expires, "generated", session.Id);
        await _secrets.PutIfAbsentAsync(metadata, secret, cancellationToken);

        await AuditAsync("secret.generate", principalId, session.Project, null, session.Id, null, null, null,
            "created",
            new Dictionary<string, string?> { ["secretReference"] = reference, ["expiresAt"] = expires.ToString("O") },
            cancellationToken);

        return new SecretGenerateOutput(reference, expires);
    }

    public Task<SimpleStatusOutput> PutSecretAsync(SecretPutInput input, CancellationToken cancellationToken = default) =>
        StoreAsync(input, "imported", cancellationToken);

    public Task<SimpleStatusOutput> PutCredentialAsync(CredentialPutInput input, CancellationToken cancellationToken = default)
    {
        var value = TypedCredentials.Encode(input, out var detected);
        return StoreAsync(new SecretPutInput(input.Reference, value, input.OwnerProject, input.TtlSeconds,
            input.ExpectedRevision, input.ExpiresAt), TypedCredentials.Prefix + input.CredentialKind, cancellationToken, detected);
    }

    private static SecretMetadata CreateMetadata(string reference, string owner, string kind, DateTimeOffset now,
        int? ttl, DateTimeOffset? manual, DateTimeOffset? detected, SecretMetadata? previous = null)
    {
        if (manual <= now) throw new BrokerException("invalid_expiry", "Choose a future expiration.");
        DateTimeOffset? expires = ttl is > 0 ? now.AddSeconds(Math.Clamp(ttl.Value, 60, 30 * 24 * 3600)) : null;
        if (manual != null && (expires == null || manual < expires)) expires = manual;
        string? source = expires != null ? "manual" : null;
        if (detected != null && (expires == null || detected <= expires))
        {
            expires = detected;
            source = kind is "credential:Pfx" or "credential:Pem" ? "certificate" : "jwt";
        }
        var metadata = new SecretMetadata(reference, owner, null, now, expires, kind, Disabled: previous?.Disabled ?? false,
            History: previous?.History, ExpirySource: source);
        return Changed(metadata, previous == null ? "create" : "replace", now);
    }

    private async Task<SimpleStatusOutput> StoreAsync(SecretPutInput input, string kind, CancellationToken cancellationToken, DateTimeOffset? detected = null,
        string? origin = null, Action? checkSession = null)
    {
        if (string.IsNullOrWhiteSpace(input.Reference) || input.Reference.Any(char.IsControl))
            throw new BrokerException("invalid_secret_reference", "Invalid secret reference.");
        ValidateSegment(input.OwnerProject, "owner_project");
        if (input.Reference.StartsWith("local/", StringComparison.OrdinalIgnoreCase))
            throw new BrokerException("reserved_reference", "The local namespace is reserved for generated credentials.");
        await _editing.WaitAsync(cancellationToken);
        try
        {
            var previous = _secrets is IManagedSecretStore ? await _secrets.GetMetadataAsync(input.Reference, cancellationToken) : null;
            if (previous?.Revocation is { Completed: false })
                throw new BrokerException("revocation_pending", "Cancel the pending revocation before changing the credential.");
            if (input.ExpectedRevision != null && previous != null &&
                (previous.Kind != kind || previous.OwnerProject != input.OwnerProject)) throw TypedCredentials.Mismatch();
            foreach (var resource in _resources.List().Where(r => Uses(r, input.Reference)))
            {
                var expected = resource.Api == null && resource.Ssh == null && resource.ProcessProfile?.CredentialReference == null ? "imported"
                    : TypedCredentials.Prefix + resource.CredentialKind;
                if (kind != expected) throw TypedCredentials.Mismatch();
            }
            if (_secrets is IManagedSecretStore || Security.VerifyEdits)
                await AuthorizeVaultAsync(input.Reference, input.ExpectedRevision, previous, "replace", cancellationToken);
            var metadata = CreateMetadata(input.Reference, input.OwnerProject, kind, UtcNow(), input.TtlSeconds,
                input.ExpiresAt, detected, previous) with { ImportOrigin = origin };
            lock (_gate)
            {
                checkSession?.Invoke();
                StartChange(input.Reference);
            }
            await _secrets.PutAsync(metadata, input.Value, cancellationToken);
        }
        finally { FinishChange(); }

        await AuditAsync("secret.put", "local-admin", input.OwnerProject, null, null, null, null, null,
            "stored", new Dictionary<string, string?> { ["secretReference"] = input.Reference }, cancellationToken);

        return new SimpleStatusOutput(true, "stored");
    }

    public async Task<SimpleStatusOutput> ReleaseGrantAsync(
        string principalId,
        ReleaseGrantInput input,
        CancellationToken cancellationToken = default)
    {
        List<string> executionIds;
        GrantRecord grant;

        lock (_gate)
        {
            grant = GetGrantLocked(principalId, input.GrantId);
            if (grant.State != GrantState.Active)
                return new SimpleStatusOutput(true, grant.State.ToString());

            var revoked = _grants.Values.Where(g => g.Id == grant.Id || g.ParentConsentId == grant.Id)
                .Select(g => g.Id).ToHashSet();
            foreach (var id in revoked)
                EndGrantLocked(_grants[id], GrantState.Revoked);
            executionIds = _executions.Values
                .Where(e => revoked.Contains(e.View.GrantId) && e.View.State is ExecutionState.Starting or ExecutionState.Running)
                .Select(e => e.View.Id)
                .ToList();

            foreach (var id in executionIds)
                _executions[id].Cancellation.Cancel();
        }

        foreach (var executionId in executionIds)
            await _processRunner.StopAsync(executionId, cancellationToken);

        await AuditAsync("access.release", principalId, null, grant.ResourceId, grant.SessionId, grant.RequestId, grant.Id, null,
            "revoked", new Dictionary<string, string?>(), cancellationToken);

        return new SimpleStatusOutput(true, "revoked");
    }

    public async Task<SimpleStatusOutput> RevokeGrantAdminAsync(
        RevokeGrantInput input,
        CancellationToken cancellationToken = default)
    {
        GrantRecord grant;
        lock (_gate)
        {
            if (!_grants.TryGetValue(input.GrantId, out grant!))
                throw new BrokerException("grant_not_found", $"Unknown grant '{input.GrantId}'.");
        }

        return await ReleaseGrantAsync(grant.PrincipalId, new ReleaseGrantInput(input.GrantId), cancellationToken);
    }

    public async Task<SimpleStatusOutput> RevokeClientAsync(
        string principalId,
        CancellationToken cancellationToken = default)
    {
        List<string> executionIds;
        int sessionCount;
        int grantCount;

        lock (_gate)
        {
            var sessionIds = _sessions.Values
                .Where(s => BelongsTo(s.PrincipalId, principalId))
                .Select(s => s.Id)
                .ToHashSet(StringComparer.Ordinal);
            sessionCount = sessionIds.Count;

            foreach (var request in _requests.Values.Where(r => sessionIds.Contains(r.SessionId) && r.State == AccessRequestState.Pending).ToArray())
            {
                _requests[request.Id] = request with
                {
                    State = AccessRequestState.Cancelled,
                    DecisionAt = UtcNow(),
                    DecisionReason = "client pairing revoked"
                };
            }

            var activeGrantIds = _grants.Values
                .Where(g => BelongsTo(g.PrincipalId, principalId) && g.State == GrantState.Active)
                .Select(g => g.Id)
                .ToHashSet(StringComparer.Ordinal);
            grantCount = activeGrantIds.Count;

            foreach (var grantId in activeGrantIds)
                EndGrantLocked(_grants[grantId], GrantState.Revoked);

            executionIds = _executions.Values
                .Where(e => activeGrantIds.Contains(e.View.GrantId) && e.View.State is ExecutionState.Starting or ExecutionState.Running)
                .Select(e => e.View.Id)
                .ToList();

            foreach (var executionId in executionIds)
                _executions[executionId].Cancellation.Cancel();

            foreach (var sessionId in sessionIds)
                _sessions.Remove(sessionId);
            PersistStateLocked();
        }

        foreach (var executionId in executionIds)
            await _processRunner.StopAsync(executionId, cancellationToken);

        await AuditAsync("client.revoke", principalId, null, null, null, null, null, null,
            "revoked", new Dictionary<string, string?>
            {
                ["sessionCount"] = sessionCount.ToString(),
                ["grantCount"] = grantCount.ToString(),
                ["executionCount"] = executionIds.Count.ToString()
            }, cancellationToken);

        return new SimpleStatusOutput(true, "revoked");
    }

    public async Task<SimpleStatusOutput> CloseSessionAsync(
        string principalId,
        CloseSessionInput input,
        CancellationToken cancellationToken = default)
    {
        SessionRecord session;
        List<string> activeGrantIds;

        lock (_gate)
        {
            session = GetSessionLocked(principalId, input.SessionId);
            activeGrantIds = _grants.Values
                .Where(g => g.SessionId == session.Id && g.State == GrantState.Active)
                .Select(g => g.Id)
                .ToList();
            foreach (var request in _requests.Values.Where(r => r.SessionId == session.Id && r.State == AccessRequestState.Pending).ToArray())
            {
                _requests[request.Id] = request with
                {
                    State = AccessRequestState.Cancelled,
                    DecisionAt = UtcNow(),
                    DecisionReason = "session closed"
                };
            }
            _sessions.Remove(session.Id);
            PersistStateLocked();
        }

        foreach (var grantId in activeGrantIds)
            await ReleaseGrantAsync(principalId, new ReleaseGrantInput(grantId), CancellationToken.None);

        await AuditAsync("session.close", principalId, session.Project, null, session.Id, null, null, null,
            "closed", new Dictionary<string, string?>(), cancellationToken);

        return new SimpleStatusOutput(true, "closed");
    }

    public async Task SweepExpiredAsync(CancellationToken cancellationToken = default)
    {
        List<(string Principal, string GrantId)> expired = new();
        var stateChanged = false;

        lock (_gate)
        {
            var now = UtcNow();

            foreach (var grant in _grants.Values.ToArray())
            {
                if (grant.State == GrantState.Active && grant.ExpiresAt <= now)
                {
                    EndGrantLocked(grant, GrantState.Expired);
                    expired.Add((grant.PrincipalId, grant.Id));
                    stateChanged = true;

                    foreach (var holder in _executions.Values.Where(e =>
                                 e.View.GrantId == grant.Id &&
                                 e.View.State is ExecutionState.Starting or ExecutionState.Running))
                    {
                        holder.Cancellation.Cancel();
                    }
                }
            }

            stateChanged |= ExpirePendingLocked(now);

            if (stateChanged)
                PersistStateLocked();
        }

        foreach (var item in expired)
        {
            List<string> ids;
            lock (_gate)
                ids = _executions.Values
                    .Where(e => e.View.GrantId == item.GrantId &&
                                e.View.State is ExecutionState.Starting or ExecutionState.Running)
                    .Select(e => e.View.Id)
                    .ToList();

            foreach (var id in ids)
                await _processRunner.StopAsync(id, cancellationToken);
        }
    }

    private async Task ExecuteProcessCoreAsync(
        string principalId,
        SessionRecord session,
        GrantRecord initialGrant,
        ResourceDefinition resource,
        string executionId,
        ProcessRunInput input,
        CancellationToken outerCancellation)
    {
        ExecutionStateHolder holder;
        ProcessProfileDefinition profile = resource.ProcessProfile!;


        lock (_gate)
            holder = _executions[executionId];

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(outerCancellation, holder.Cancellation.Token);
        var secretValues = new List<string>();

        try
        {
            lock (_gate)
            {
                // Re-authorize immediately before resolving and handing over secrets.
                var currentGrant = GetGrantLocked(principalId, initialGrant.Id);
                GetSessionLocked(principalId, currentGrant.SessionId);
                if (currentGrant.State != GrantState.Active)
                    throw new BrokerException("grant_inactive", $"Grant is {currentGrant.State}.");
                if (currentGrant.ExpiresAt <= UtcNow())
                    throw new BrokerException("grant_expired", "Grant expired before process start.");
            }

            var launch = ProcessProfileResolver.Resolve(profile);
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (profile.ScriptMode is { } mode)
            {
                var path = TrustedScript.Validate(profile, launch);
                var script = await File.ReadAllBytesAsync(path, linked.Token);
                if (!Convert.ToHexString(SHA256.HashData(script)).Equals(launch.ScriptSha256, StringComparison.OrdinalIgnoreCase))
                    throw new BrokerException("script_changed", "Script content differs from the approved version.");
                // Execute exactly the verified bytes. Do not reopen a mutable script path after checking it.
                var source = new UTF8Encoding(false, true).GetString(script).TrimStart((char)0xfeff);
                launch = launch with { FixedArguments = ["-NoProfile", "-NonInteractive", "-EncodedCommand",
                    Convert.ToBase64String(Encoding.Unicode.GetBytes(source))] };
                env["CB_SCRIPT_MODE"] = mode;
            }

            var bindings = profile.CredentialReference is { } typedReference
                ? new Dictionary<string, string> { [""] = typedReference } : profile.StaticSecretBindings;
            var suppressOutput = false;
            foreach (var staticBinding in bindings)
            {
                var metadata = await _secrets.GetMetadataAsync(staticBinding.Value, linked.Token);
                suppressOutput |= metadata?.ImportOrigin != null;
                TypedCredentials.CheckMetadata(resource, metadata);
                if (metadata?.ExpiresAt is { } deadline)
                {
                    var remaining = deadline - UtcNow();
                    if (remaining <= TimeSpan.Zero) throw new BrokerException("credential_expired", "Credential expired.");
                    if (deadline < initialGrant.ExpiresAt)
                    {
                        linked.CancelAfter(remaining);
                        initialGrant = initialGrant with { ExpiresAt = deadline };
                    }
                }
                var value = await _secrets.ResolveAsync(staticBinding.Value, linked.Token);
                if (DeliveryFields(resource) is { } fields)
                {
                    var values = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(value)
                        ?? throw TypedCredentials.Mismatch();
                    foreach (var field in fields)
                    {
                        if (!values.TryGetValue(field.Name, out var item))
                        {
                            if (field.Optional) continue;
                            throw TypedCredentials.Mismatch();
                        }
                        env.Add(field.EnvironmentVariable, item);
                        secretValues.Add(item);
                    }
                }
                else
                {
                    env[staticBinding.Key] = value;
                    secretValues.Add(value);
                }
            }

            if (input.SecretBindings is not null)
            {
                var allowedVars = new HashSet<string>(
                    profile.AllowedDynamicEnvironmentVariables,
                    StringComparer.OrdinalIgnoreCase);

                foreach (var pair in input.SecretBindings)
                {
                    if (!allowedVars.Contains(pair.Key))
                        throw new BrokerException("env_binding_denied", $"Environment variable '{pair.Key}' is not allowed by this process profile.");

                    var expectedPrefix = $"local/{session.Project}/";
                    if (!pair.Value.StartsWith(expectedPrefix, StringComparison.Ordinal))
                        throw new BrokerException("secret_scope_denied", "Dynamic secret reference is outside the session project.");

                    var metadata = await _secrets.GetMetadataAsync(pair.Value, linked.Token)
                        ?? throw new BrokerException("secret_not_found", $"Secret '{pair.Value}' does not exist.");

                    if (metadata.Kind != "generated" || metadata.SessionId != session.Id || !string.Equals(metadata.OwnerProject, session.Project, StringComparison.Ordinal))
                        throw new BrokerException("secret_scope_denied", "Secret belongs to another project.");

                    var value = await _secrets.ResolveAsync(pair.Value, linked.Token);
                    env[pair.Key] = value;
                    secretValues.Add(value);
                }
            }

            var args = new List<string>(launch.FixedArguments);
            if (input.AdditionalArguments is { Count: > 0 })
            {
                if (!profile.AllowAdditionalArguments)
                    throw new BrokerException("arguments_denied", "This process profile does not allow caller-supplied arguments.");

                args.AddRange(input.AdditionalArguments);
            }

            lock (_gate)
            {
                holder.View = holder.View with
                {
                    State = ExecutionState.Running,
                    StartedAt = UtcNow()
                };
            }

            linked.Token.ThrowIfCancellationRequested();

            await AuditAsync("execution.start", principalId, session.Project, resource.Id, session.Id,
                initialGrant.RequestId, initialGrant.Id, executionId, "running",
                new Dictionary<string, string?>
                {
                    ["profileVersion"] = VersionOf(resource),
                    ["consentId"] = initialGrant.ParentConsentId,
                    ["executable"] = launch.Executable,
                    ["secretBindingCount"] = env.Count.ToString()
                },
                linked.Token);

            var result = await _processRunner.RunAsync(
                executionId,
                new ProcessSpec(launch.Executable, launch.WorkingDirectory, args, env, profile.Isolation),
                linked.Token);

            var stdout = suppressOutput ? "" : SecretRedactor.Redact(result.Stdout, secretValues);
            var stderr = suppressOutput ? "" : SecretRedactor.Redact(result.Stderr, secretValues);

            lock (_gate)
            {
                holder.View = holder.View with
                {
                    State = result.ExitCode == 0 ? ExecutionState.Completed : ExecutionState.Failed,
                    CompletedAt = UtcNow(),
                    ExitCode = result.ExitCode,
                    Stdout = stdout,
                    Stderr = stderr
                };
            }

            await AuditAsync("execution.complete", principalId, session.Project, resource.Id, session.Id,
                initialGrant.RequestId, initialGrant.Id, executionId,
                result.ExitCode == 0 ? "completed" : "failed",
                new Dictionary<string, string?> { ["exitCode"] = result.ExitCode.ToString() },
                CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                holder.View = holder.View with
                {
                    State = ExecutionState.Cancelled,
                    CompletedAt = UtcNow(),
                    Stderr = "Execution cancelled by broker."
                };
            }

            await AuditAsync("execution.complete", principalId, session.Project, resource.Id, session.Id,
                initialGrant.RequestId, initialGrant.Id, executionId, "cancelled",
                new Dictionary<string, string?>(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                holder.View = holder.View with
                {
                    State = ExecutionState.Failed,
                    CompletedAt = UtcNow(),
                    Stderr = ex is BrokerException ? ex.Message : "Execution failed. See broker diagnostics."
                };
            }

            await AuditAsync("execution.complete", principalId, session.Project, resource.Id, session.Id,
                initialGrant.RequestId, initialGrant.Id, executionId, "failed",
                new Dictionary<string, string?> { ["errorType"] = ex.GetType().Name },
                CancellationToken.None);
        }
        finally
        {
            foreach (var value in secretValues)
            {
                // Managed strings cannot be reliably zeroed. Keep lifetime short and drop references.
                _ = value;
            }
            secretValues.Clear();
        }
    }

    private AccessRequestOutput ToAccessOutput(
        AccessRequestRecord request,
        GrantRecord? grant,
        PolicyDecision decision) =>
        new(
            request.Id,
            request.State,
            grant?.IsConsent == true ? null : grant?.Id,
            grant?.ExpiresAt,
            string.Join(",", request.Operations),
            decision.EnforcementMode,
            decision.RevocationGuarantee, grant?.IsConsent == true ? grant.Id : null);

    private GrantRecord CreateGrantLocked(
        AccessRequestRecord request,
        int ttlSeconds,
        string approvedBy,
        string enforcementMode)
    {
        var now = UtcNow();
        var session = _sessions[request.SessionId];
        var expiresAt = now.AddSeconds(ttlSeconds);
        if (request.CredentialExpiry is { } end && expiresAt > end) expiresAt = end;
        if (expiresAt > session.ExpiresAt)
            expiresAt = session.ExpiresAt;

        var grant = new GrantRecord(
            NewId(request.Reusable ? "consent" : "grt"),
            request.Id,
            request.PrincipalId,
            request.SessionId,
            request.ResourceId,
            request.Operations,
            request.Delivery,
            GrantState.Active,
            now,
            expiresAt,
            approvedBy,
            enforcementMode, request.Reusable);

        _grants.Add(grant.Id, grant);
        return grant;
    }

    private GrantRecord? FindGrantByRequestLocked(string requestId) =>
        _grants.Values.FirstOrDefault(g => g.RequestId == requestId);

    private SessionRecord GetSessionLocked(string principalId, string sessionId)
    {
        SweepStateLocked();

        if (!_sessions.TryGetValue(sessionId, out var session))
            throw new BrokerException("session_not_found", $"Unknown session '{sessionId}'.");

        EnsurePrincipal(principalId, session.PrincipalId);

        if (session.ExpiresAt <= UtcNow())
            throw new BrokerException("session_expired", "Session has expired.");

        return session;
    }

    private GrantRecord GetActiveGrantLocked(string principalId, string grantId)
    {
        var grant = GetGrantLocked(principalId, grantId);
        if (grant.State != GrantState.Active)
            throw new BrokerException("grant_inactive", $"Grant is {grant.State}.");

        if (grant.ExpiresAt <= UtcNow())
        {
            EndGrantLocked(grant, GrantState.Expired);
            PersistStateLocked();
            throw new BrokerException("grant_expired", "Grant has expired.");
        }

        return grant;
    }

    private GrantRecord GetGrantLocked(string principalId, string grantId)
    {
        if (!_grants.TryGetValue(grantId, out var grant))
            throw new BrokerException("grant_not_found", $"Unknown grant '{grantId}'.");

        EnsurePrincipal(principalId, grant.PrincipalId);
        return grant;
    }

    private void SweepStateLocked()
    {
        var now = UtcNow();
        var changed = false;

        foreach (var id in _grants.Keys.ToArray())
        {
            var grant = _grants[id];
            if (grant.State == GrantState.Active && grant.ExpiresAt <= now)
            {
                EndGrantLocked(grant, GrantState.Expired);
                foreach (var holder in _executions.Values.Where(h => h.View.GrantId == id &&
                             h.View.State is ExecutionState.Running or ExecutionState.Starting))
                    holder.Cancellation.Cancel();
                changed = true;
            }
        }

        changed |= ExpirePendingLocked(now);
        if (changed)
            PersistStateLocked();
    }

    private bool ExpirePendingLocked(DateTimeOffset now)
    {
        var changed = false;
        foreach (var request in _requests.Values.ToArray())
        {
            if (request.State != AccessRequestState.Pending || !PendingExpired(request, now)) continue;
            _requests[request.Id] = request with
            {
                State = AccessRequestState.Expired,
                DecisionAt = now,
                DecisionReason = request.CredentialExpiry <= now ? "credential expired" : "session expired"
            };
            changed = true;
        }
        return changed;
    }

    private bool PendingExpired(AccessRequestRecord request, DateTimeOffset now) =>
        request.CredentialExpiry <= now || !_sessions.TryGetValue(request.SessionId, out var session) || session.ExpiresAt <= now;

    private void RestorePersistentState(BrokerPersistentState state)
    {
        if (state.SchemaVersion != 2)
            throw new InvalidDataException($"Unsupported broker state schema {state.SchemaVersion}.");

        var now = UtcNow();
        foreach (var session in state.Sessions)
        {
            if (session.ExpiresAt > now && !session.VerifiedConversation)
                _sessions.Add(session.Id, session);
        }

        foreach (var original in state.Requests.OrderBy(r => r.CreatedAt))
        {
            var request = original;
            if (request.State == AccessRequestState.Approved)
            {
                request = request with
                {
                    State = AccessRequestState.Cancelled,
                    DecisionAt = now,
                    DecisionReason = "broker restarted; active grants fail closed and were not restored"
                };
            }
            else if (request.State == AccessRequestState.Pending &&
                     PendingExpired(request, now))
            {
                request = request with
                {
                    State = AccessRequestState.Expired,
                    DecisionAt = now,
                    DecisionReason = "session or credential expired while broker was stopped"
                };
            }

            if (request.State == AccessRequestState.Pending &&
                (!CurrentVersion(request) || request.PrincipalId.Contains("|scope:", StringComparison.Ordinal)))
                request = request with { State = AccessRequestState.Cancelled, DecisionAt = now, DecisionReason = "Profile or conversation expired" };
            _requests.Add(request.Id, request);
        }

        foreach (var entry in state.IdempotencyIndex)
        {
            if (entry.Key.Length != 64 || !_requests.ContainsKey(entry.Value) || !_idempotency.TryAdd(entry.Key, entry.Value))
                throw new InvalidDataException("Persistent broker state contains an invalid idempotency index.");
        }

        PersistStateLocked();
    }

    private void PersistStateLocked()
    {
        if (_stateStore is null)
            return;

        var now = UtcNow();
        var sessions = _sessions.Values.Where(s => s.ExpiresAt > now).ToArray();
        var requests = _requests.Values
            .OrderByDescending(r => r.CreatedAt)
            .Take(10_000)
            .OrderBy(r => r.CreatedAt)
            .Select(r => r with { Reason = null, DecisionReason = null, IdempotencyKey = null })
            .ToArray();
        var requestIds = requests.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var idempotencyIndex = _idempotency
            .Where(entry => requestIds.Contains(entry.Value))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        _stateStore.Save(new BrokerPersistentState(2, sessions, requests, idempotencyIndex));
    }

    private DateTimeOffset UtcNow() => _time.GetUtcNow();

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}";

    private static void ValidatePrincipal(string principalId)
    {
        if (string.IsNullOrWhiteSpace(principalId) || principalId.Length > 256)
            throw new BrokerException("invalid_principal", "Invalid principal.");
    }

    private static void ValidateSegment(string value, string field)
    {
        if (!SafeSegment.IsMatch(value))
            throw new BrokerException("invalid_input", $"{field} must match {SafeSegment}.");
    }

    private static void EnsurePrincipal(string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new BrokerException("principal_mismatch", "The object belongs to another client principal.");
    }

    private static string ComputeRequestHash(string principalId, AccessRequestInput input)
    {
        var canonical = string.Join('\n',
            principalId,
            input.SessionId,
            input.ResourceId,
            string.Join(",", input.Operations.OrderBy(x => x, StringComparer.Ordinal)),
            input.RequestedTtlSeconds,
            input.Delivery,
            input.Reason ?? "", input.Reusable, input.Environment);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string ComputeIdempotencyKey(string principalId, string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{principalId}\n{key}")));

    private Task AuditAsync(
        string eventType,
        string principal,
        string? project,
        string? resource,
        string? session,
        string? request,
        string? grant,
        string? execution,
        string decision,
        IReadOnlyDictionary<string, string?> metadata,
        CancellationToken cancellationToken) =>
        _audit.WriteAsync(new AuditEvent(
            NewId("aud"),
            UtcNow(),
            eventType,
            principal,
            project,
            resource,
            session,
            request,
            grant,
            execution,
            decision,
            metadata), cancellationToken);

    private sealed class ExecutionStateHolder
    {
        public ExecutionStateHolder(ExecutionRecordView view, CancellationTokenSource cancellation)
        {
            View = view;
            Cancellation = cancellation;
        }

        public ExecutionRecordView View { get; set; }
        public CancellationTokenSource Cancellation { get; }
    }
}

public sealed class BrokerException : Exception
{
    public BrokerException(string code, string message) : base(message) => Code = code;
    public string Code { get; }
}
