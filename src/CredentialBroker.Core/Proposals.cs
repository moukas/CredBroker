using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public sealed partial class BrokerRuntime
{
    // Proposals are short-lived. Restarting the broker discards them, including pending decisions.
    private sealed record Change(PendingRequestView View, VaultItem? Target, string State = "Pending", string? Result = null);
    private readonly Dictionary<string, Change> _changes = new();

    private static BrokerException InvalidChange() => new("invalid_proposal", "Check source, target profile and policy.");
    private static string ProposalClient(string principal) => principal.Split("|client:").Last().Split("|scope:")[0];

    private void SweepChangesLocked()
    {
        var now = UtcNow();
        foreach (var (id, change) in _changes.ToArray())
        {
            if (change.State == "Saving") continue;
            if (change.View.Deadline <= now.AddMinutes(-10)) _changes.Remove(id);
            else if (change.State == "Pending" && (change.View.Deadline <= now ||
                !_sessions.ContainsKey(change.View.SessionId!))) _changes[id] = change with { State = "Expired" };
        }
    }

    private IEnumerable<PendingRequestView> PendingProposalsLocked()
    {
        SweepChangesLocked();
        return _changes.Values.Where(c => c.State == "Pending").Select(c => c.View);
    }

    private Change ChangeLocked(string id)
    {
        SweepChangesLocked();
        return _changes.GetValueOrDefault(id) ?? throw new BrokerException("request_not_found", "Unknown proposal.");
    }

    public ProposalStatus ChangeStatus(string principal, string id)
    {
        lock (_gate)
        {
            var c = ChangeLocked(id);
            EnsurePrincipal(principal, c.View.PrincipalId);
            return new(id, c.State, c.View.Deadline!.Value, c.Result);
        }
    }

    public async Task<ProposalStatus> ProposeAsync(string principal, CredentialProposal input, bool configuredFile, CancellationToken ct)
    {
        static bool Label(string? s, int max) => !string.IsNullOrWhiteSpace(s) && s.Trim() == s &&
            s.Length <= max && !s.Any(char.IsControl);
        lock (_gate) GetSessionLocked(principal, input.SessionId);
        if (input.Source == "project")
        {
            if (input.Selection is not { Line: >= 1 and <= 8388608, Column: >= 1 and <= 8388608, Count: >= 1 and <= 16384 } sel ||
                !Label(sel.File, 200) || sel.File is "." or ".." || sel.File.IndexOfAny(['/', '\\', ':']) >= 0)
                throw InvalidChange();
            input = input with { ModelExposed = true };
        }
        else if (input.Selection != null) throw InvalidChange();
        if (input.Source is not ("generate" or "dotenv" or "project") ||
            input.Source != "dotenv" && input.EnvKey != null ||
            !ProposalSecrets.ValidPolicy(input.Length, input.Policy) ||
            input.Source == "dotenv" && !ProposalSecrets.ValidKey(input.EnvKey ?? "") ||
            input.Source == "generate" && input.ModelExposed ||
            input.Purpose != null && !Label(input.Purpose, 320)) throw InvalidChange();

        ResourceView? profile = null;
        VaultItem? target = null;
        if (input.ResourceId != null)
        {
            if (input.Name != null || input.Service != null || input.Environment != null || input.Kind != null)
                throw InvalidChange();
            var items = await VaultAsync(ct);
            lock (_gate)
            {
                profile = ListResources(principal).SingleOrDefault(p => p.Id == input.ResourceId);
                if (profile?.CredentialFields == null) throw InvalidChange();
                target = items.SingleOrDefault(i => i.Profiles.Any(p => p.Id == profile.Id && p.Version == profile.Version));
                // No changes to other profiles via a shared reference.
                if (target == null || target.Profiles.Length != 1 || target.Kind != profile.CredentialKind) throw InvalidChange();
            }
        }
        else if (!Label(input.Service, 100) || input.Service!.Contains('/') || !Label(input.Name, 120) ||
            input.Environment == null || !Enum.IsDefined(input.Environment.Value)) throw InvalidChange();

        var kind = profile?.CredentialKind ?? input.Kind ?? (input.Source == "generate" ? "Password" : "Token");
        if (kind is not ("Token" or "ApiKey" or "Password" or "ConnectionString") ||
            input.Source == "generate" && kind != "Password") throw InvalidChange();
        var service = profile?.ServerId ?? input.Service!;
        var name = profile?.DisplayName ?? input.Name!;
        var env = profile?.Environment ?? input.Environment!.Value;
        var id = NewId("chg");
        var now = UtcNow();
        PendingRequestView view;
        lock (_gate)
        {
            var session = GetSessionLocked(principal, input.SessionId);
            SweepChangesLocked();
            if (_changes.Count >= 512 || _changes.Values.Count(c => c.View.PrincipalId == principal && c.State == "Pending") >= 10)
                throw new BrokerException("proposal_limit", "Too many pending changes.");
            var deadline = session.ExpiresAt < now.AddMinutes(10) ? session.ExpiresAt : now.AddMinutes(10);
            var proposed = new ProposalView(input.Source, input.EnvKey, input.ModelExposed, input.Length, input.Policy,
                service, name, profile != null, configuredFile && input.Source == "dotenv", profile?.CheckOnly ?? false, input.Selection);
            var mode = profile?.ApprovalMode ?? (env == BrokerEnvironment.ProdAdmin ? ApprovalMode.Identity : ApprovalMode.Manual);
            var operation = profile == null ? "credential.create" : "credential.replace";
            var title = (profile == null ? "Vytvořit" : "Nahradit") + $" · {service} · {name}";
            view = new(id, principal, session.Project, profile?.Id ?? "", title, env, [operation], DeliveryMode.ProcessEnv,
                input.Purpose, (int)(deadline - now).TotalSeconds, now, session.ConversationId, session.VerifiedConversation,
                Endpoint: profile?.Endpoint, ProfileId: title, Workload: profile == null ? null : Workload(_resources.Find(profile.Id)?.ProcessProfile),
                SessionId: input.SessionId, Deadline: deadline, CredentialKind: kind,
                EnvironmentVariables: CredentialCatalog.DeliveryFields(kind, profile?.ScriptMode).Select(f => f.EnvironmentVariable).ToArray(),
                ApprovalMode: mode, Proposal: proposed);
            _changes.Add(id, new(view, target));
        }
        PendingChanged?.Invoke();
        await AuditChangeAsync(view, "pending", ct);
        return new(id, "Pending", view.Deadline!.Value);
    }

    private Task AuditChangeAsync(PendingRequestView view, string decision, CancellationToken ct) =>
        AuditAsync(view.Operations[0], view.PrincipalId, view.Project, view.ResourceId, view.SessionId, view.RequestId,
            null, null, decision, new Dictionary<string, string?> { ["source"] = view.Proposal!.Source }, ct);

    private async Task<SimpleStatusOutput> DenyProposalAsync(string id, CancellationToken ct)
    {
        Change change;
        lock (_gate)
        {
            change = ChangeLocked(id);
            if (change.State != "Pending") throw new BrokerException("invalid_state", "Already handled.");
            _changes[id] = change with { State = "Denied" };
        }
        PendingChanged?.Invoke();
        await AuditChangeAsync(change.View, "denied", ct);
        return new(true, "denied");
    }

    public async Task<SimpleStatusOutput> ApproveProposalAsync(ProposalApproval approval,
        Func<CreateAccessInput, string, Action, Task<SimpleStatusOutput>> create,
        Func<string, string> readConfigured, CancellationToken ct)
    {
        Change change;
        lock (_gate)
        {
            change = ChangeLocked(approval.Id);
            if (change.State != "Pending") throw new BrokerException("invalid_state", "Already handled.");
            _changes[approval.Id] = change with { State = "Saving" };
        }
        var view = change.View;
        var p = view.Proposal!;
        var client = ProposalClient(view.PrincipalId);
        void CheckSession()
        {
            lock (_gate)
            {
                GetSessionLocked(view.PrincipalId, view.SessionId!);
                if (view.Deadline <= UtcNow()) throw new BrokerException("invalid_state", "Proposal expired.");
            }
        }
        string? result = null;
        try
        {
            CheckSession();
            if (!p.Replace && approval.CheckOnly == (approval.Executable != null) ||
                p.Replace && (approval.CheckOnly || approval.Executable != null || approval.Arguments.Length != 0))
                throw InvalidChange();
            var origin = p.Source == "generate" ? "generated" : p.ModelExposed ? "model" : "dotenv";
            var value = p.Source switch
            {
                "generate" => ProposalSecrets.Generate(p.Length, p.Policy),
                "project" when approval.FileContent is { } literal && literal.Length == p.Selection!.Count &&
                    !literal.Any(char.IsControl) && !string.IsNullOrWhiteSpace(literal) => literal,
                "dotenv" => ProposalSecrets.Read(p.ConfiguredFile ? readConfigured(client) : approval.FileContent ?? "", p.EnvKey!),
                _ => throw InvalidChange()
            };
            var kind = view.CredentialKind!;
            var fields = new Dictionary<string, string> { [CredentialCatalog.Find(kind)!.Fields.Single().Name] = value };
            if (change.Target is { } target)
            {
                var encoded = TypedCredentials.Encode(new(target.Reference, kind, fields, target.Owner), out var detected);
                await StoreAsync(new(target.Reference, encoded, target.Owner, ExpectedRevision: target.Revision),
                    TypedCredentials.Prefix + kind, ct, detected, origin, CheckSession);
                result = view.ResourceId;
            }
            else
            {
                var saved = await create(new(p.Service, null, p.Name, view.Environment, view.ApprovalMode, [],
                    client, approval.Executable, approval.Arguments, kind, fields, null, Purpose: view.Reason), origin, CheckSession);
                result = saved.Status;
            }
        }
        finally
        {
            var state = result == null ? "Failed" : "Saved";
            lock (_gate) _changes[approval.Id] = change with { State = state, Result = result };
            PendingChanged?.Invoke();
            await AuditChangeAsync(view with { ResourceId = result ?? view.ResourceId }, state.ToLowerInvariant(), CancellationToken.None);
        }
        return new(true, "saved");
    }
}
