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
