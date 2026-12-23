using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Transport;

var home = BrokerPaths.ResolveHome();
var adminToken = LocalLaunch.AdminToken();
var admin = new LocalRpcClient(TransportEndpoints.Admin(home), "local-admin-cli", adminToken: adminToken);

var pretty = new JsonSerializerOptions(BrokerJson.Options) { WriteIndented = true };

if (args.Length == 0)
{
    Usage();
    return 1;
}

try
{
    switch (args[0].ToLowerInvariant())
    {
        case "agent":
        case "exec":
            if (args.Length != 4 || !Enum.GetNames<BrokerEnvironment>().Contains(args[2]))
                throw new ArgumentException("Expected agent or exec <resource-id> <environment> <project>.");
            var paired = new LocalRpcClient(TransportEndpoints.Public(home),
                Environment.GetEnvironmentVariable("CB_CLIENT_ID") ?? "unpaired",
                clientToken: Environment.GetEnvironmentVariable("CB_CLIENT_TOKEN"));
            using (var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
            {
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; limit.Cancel(); };
                return await RunProfile(paired, args[1], Enum.Parse<BrokerEnvironment>(args[2]), args[3], args[0].Equals("agent", StringComparison.OrdinalIgnoreCase), limit.Token);
            }
        case "call":
            RequireArgs(args, 2);
            var caller = new LocalRpcClient(TransportEndpoints.Public(home),
                Environment.GetEnvironmentVariable("CB_CLIENT_ID") ?? "unpaired",
                clientToken: Environment.GetEnvironmentVariable("CB_CLIENT_TOKEN"));
            Print(await caller.CallAsync<JsonElement>(args[1], JsonSerializer.Deserialize<JsonElement>(Console.In.ReadToEnd())));
            break;
        case "health":
            Print(await admin.CallAsync<JsonElement>("admin.health"));
            break;

        case "resources":
            Print(await admin.CallAsync<List<ResourceView>>("admin.resources.list"));
            break;

        case "pending":
            Print(await admin.CallAsync<List<PendingRequestView>>("admin.requests.pending"));
            break;

        case "approve":
            RequireArgs(args, 2);
            var approveTtl = args.Length >= 3 && int.TryParse(args[2], out var ttl) ? ttl : (int?)null;
            Print(await admin.CallAsync<GrantRecord>(
                "admin.request.approve",
                new ApproveRequestInput(args[1], approveTtl, Environment.UserName, args.Contains("--reusable"))));
            break;

        case "deny":
            RequireArgs(args, 2);
            var reason = args.Length >= 3 ? string.Join(' ', args.Skip(2)) : null;
            Print(await admin.CallAsync<SimpleStatusOutput>(
                "admin.request.deny",
                new DenyRequestInput(args[1], reason, Environment.UserName)));
            break;

        case "revoke":
            RequireArgs(args, 2);
            Print(await admin.CallAsync<SimpleStatusOutput>(
                "admin.grant.revoke",
                new RevokeGrantInput(args[1], "manual admin revoke")));
            break;

        case "client":
            RequireArgs(args, 3);
            if (args[1].Equals("pair", StringComparison.OrdinalIgnoreCase))
            {
                var host = args.Length == 5 && args[3] == "--host" ? args[4] : null;
                if (args.Length != 3 && (args.Length != 4 || args[3] != "--codex-threads") && !ThreadHosts.Supported(host))
                    throw new ArgumentException("Expected client pair <client-id> [--host codex|claude|vscode|opencode|copilot|custom].");
                Print(await admin.CallAsync<PairClientOutput>(
                    "admin.client.pair",
                    new PairClientInput(args[2], args.Length == 4, host)));
            }
            else if (args[1].Equals("bind", StringComparison.OrdinalIgnoreCase))
            {
                RequireArgs(args, 4);
                Print(await admin.CallAsync<PairClientOutput>("admin.conversation.bind",
                    new BindConversationInput(args[2], args[3])));
            }
            else if (args[1].Equals("revoke", StringComparison.OrdinalIgnoreCase))
            {
                Print(await admin.CallAsync<SimpleStatusOutput>(
                    "admin.client.revoke",
                    new RevokeClientInput(args[2])));
            }
            else
            {
                Usage();
                return 1;
            }
            break;

        case "secret":
            if (args.Length >= 3 && args[1].Equals("put", StringComparison.OrdinalIgnoreCase))
            {
                var reference = args[2];
                var ownerProject = args.Length >= 4 ? args[3] : "admin-import";
                Console.Error.Write("Secret value (input hidden): ");
                var secret = ReadSecret();
                Console.Error.WriteLine();

                if (string.IsNullOrEmpty(secret))
                    throw new InvalidOperationException("Secret value cannot be empty.");

                try
                {
                    Print(await admin.CallAsync<SimpleStatusOutput>(
                        "admin.secret.put",
                        new SecretPutInput(reference, secret, ownerProject)));
                }
                finally
                {
                    // Managed strings cannot be reliably zeroed; avoid retaining it longer than necessary.
                    secret = string.Empty;
                }
            }
            else
            {
                Usage();
                return 1;
            }
            break;

        default:
            Usage();
            return 1;
    }

    return 0;
}
catch (OperationCanceledException) { return 130; }
catch (RpcCallException ex)
{
    Console.Error.WriteLine($"Broker error [{ex.Code}]: {ex.Message}");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 3;
}

async Task<int> RunProfile(LocalRpcClient client, string resource, BrokerEnvironment environment,
    string project, bool agent, CancellationToken ct)
{
    var profiles = await client.CallAsync<ResourceView[]>("resources.list", null, ct);
    var profile = profiles.SingleOrDefault(p => p.Id == resource && p.Environment == environment)
        ?? throw new InvalidOperationException("No matching profile in this environment.");
    var api = profile.AllowedDeliveries is [DeliveryMode.ApiConnector] &&
        profile.AllowedOperations is ["teamcity.builds.latest" or "jira.issue.status"];
    var ssh = profile.AllowedDeliveries is [DeliveryMode.SshBroker] && profile.AllowedOperations is ["ssh.exec"];
    var shared = profile.AllowedDeliveries is [DeliveryMode.SshBroker] && profile.AllowedOperations is ["ssh.agent"];
    if (shared != agent) throw new InvalidOperationException("Use agent only with a shared SSH agent profile.");
    if (!agent && !api && !ssh && !profile.ProcessExecutionImplemented)
        throw new InvalidOperationException("No supported operation for this profile.");
    var session = await client.CallAsync<OpenSessionOutput>("session.open", new OpenSessionInput(project, 900), ct);
    try
    {
        var access = await client.CallAsync<AccessRequestOutput>("access.request",
            new AccessRequestInput(session.SessionId, resource, [agent || api || ssh ? profile.AllowedOperations[0] : "process.run"],
                agent ? 300 : 900, agent || ssh ? DeliveryMode.SshBroker : api ? DeliveryMode.ApiConnector : DeliveryMode.ProcessEnv, agent ? "CLI shared SSH agent" : "CLI exec", Environment: environment), ct);
        var grant = access.GrantId;
        if (grant == null) Console.Error.WriteLine("Waiting for approval " + access.RequestId);
        while (grant == null)
        {
            await Task.Delay(500, ct);
            var status = await client.CallAsync<AccessRequestRecord>("access.status", new AccessStatusInput(access.RequestId), ct);
            if (status.State == AccessRequestState.Pending) continue;
            if (status.State != AccessRequestState.Approved) throw new InvalidOperationException(status.State.ToString());
            var inventory = await client.CallAsync<AccessInventory>("access.list", null, ct);
            grant = inventory.Grants.Single(g => g.RequestId == access.RequestId).Id;
        }
        if (agent)
        {
            var endpoint = await client.CallAsync<AgentEndpoint>("ssh.agent", new SshExecuteInput(grant), ct);
            Console.Error.WriteLine($"SSH_AUTH_SOCK below. Valid until {endpoint.ExpiresAt:O}. Ctrl+C stops new signatures.");
            Console.WriteLine(endpoint.Socket);
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < endpoint.ExpiresAt)
            {
                await Task.Delay(1000, ct);
                var state = await client.CallAsync<GrantRecord>("access.status", new AccessStatusInput(grant), ct);
                if (state.State != GrantState.Active) break;
            }
            return 0;
        }
        if (ssh)
        {
            var remote = await client.CallAsync<SshExecuteOutput>("ssh.execute", new SshExecuteInput(grant), ct);
            Print(remote);
            return remote.ExitCode;
        }
        if (api)
        {
            Print(await client.CallAsync<ApiReadResult>("api.execute", new ApiExecuteInput(grant), ct));
            return 0;
        }
        var run = await client.CallAsync<ProcessRunOutput>("process.run", new ProcessRunInput(grant), ct);
        while (true)
        {
            var result = await client.CallAsync<ExecutionRecordView>("execution.status", new ExecutionStatusInput(run.ExecutionId), ct);
            if (result.State is not (ExecutionState.Starting or ExecutionState.Running))
            {
                Console.Write(result.Stdout);
                Console.Error.Write(result.Stderr);
                return result.State == ExecutionState.Completed ? result.ExitCode ?? 0 : 1;
            }
            await Task.Delay(250, ct);
        }
    }
    finally
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.CallAsync<SimpleStatusOutput>("session.close", new CloseSessionInput(session.SessionId), cleanup.Token);
    }
}

void Print<T>(T value) =>
    Console.WriteLine(JsonSerializer.Serialize(value, pretty));

static void RequireArgs(string[] values, int count)
{
    if (values.Length < count)
        throw new ArgumentException("Missing command argument.");
}

static string ReadSecret()
{
    if (Console.IsInputRedirected)
        throw new InvalidOperationException("Refusing to read a secret from redirected stdin in this prototype.");

    var sb = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);

        if (key.Key == ConsoleKey.Enter)
            break;

        if (key.Key == ConsoleKey.Backspace)
        {
            if (sb.Length > 0)
                sb.Length--;
            continue;
        }

        if (!char.IsControl(key.KeyChar))
            sb.Append(key.KeyChar);
    }

    return sb.ToString();
}

static void Usage()
{
    Console.Error.WriteLine("""
cbctl prototype commands:
  agent <resource-id> <environment> <project>  (prints SSH_AUTH_SOCK, stays in foreground)
  exec <resource-id> <environment> <project>  (paired client)
  health
  resources
  pending
  approve <request-id> [ttl-seconds]
  deny <request-id> [reason]
  revoke <grant-id>
  client pair <client-id> [--host codex|claude|vscode|opencode|copilot|custom]   Protect the returned token.
  client bind <client-id> <conversation-id>   Dedicated token for one isolated MCP instance.
  client revoke <client-id>
  secret put <secret-reference> [owner-project]
""");
}
