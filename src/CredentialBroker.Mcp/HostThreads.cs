using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Transport;

namespace CredentialBroker.Mcp;

// The stdio read loop dispatches serially. Only trusted transport metadata
// selects the scoped RPC client. Never look inside model-supplied arguments.
internal sealed class HostThreads(string host, LocalTransportEndpoint endpoint, string principal, LocalRpcClient bootstrap)
{
    private readonly Dictionary<string, (LocalRpcClient Client, DateTimeOffset Until)> clients = new(StringComparer.Ordinal);

    public async Task<LocalRpcClient> ForCallAsync(JsonElement root)
    {
        var parameters = Single(root, "params");
        var name = Text(parameters, "name");
        if (name == "broker_help") return bootstrap;
        var meta = Single(parameters, "_meta");
        var id = host switch
        {
            "codex" => Text(meta, "threadId"),
            "vscode" => Normalize(Text(meta, "vscode.conversationId")),
            "opencode" => Text(meta, "credbroker/opencodeSessionId"),
            "copilot" => Normalize(Text(meta, "credbroker/copilotSessionId")),
            "custom" => Normalize(Text(meta, "credbroker/sessionId")),
            "claude" => (await bootstrap.CallAsync<ClaudeCall>("claude.consume",
                new ClaudeCall(Text(meta, "claudecode/toolUseId"), name))).Session!,
            _ => throw InvalidMetadata()
        };
        if (!ThreadHosts.ValidId(id) || host == "codex" && !ThreadHosts.Uuid(id))
            throw InvalidMetadata();
        // Keep Codex's original one-process-per-thread contract.
        if (host == "codex" && clients.Count != 0 && !clients.ContainsKey(id))
            throw new McpException(-32602, "thread_mismatch: Start a separate MCP process for this thread.");

        var now = DateTimeOffset.UtcNow;
        if (clients.TryGetValue(id, out var current) && current.Until > now) return current.Client;
        foreach (var key in clients.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray())
            clients.Remove(key);
        if (clients.Count >= 512) throw new McpException(-32010, "Too many active conversations. Restart MCP.");
        var binding = await bootstrap.CallAsync<PairClientOutput>("host.thread.open", new HostThreadInput(host, id));
        var client = new LocalRpcClient(endpoint, principal, binding.ClientToken);
        clients.Add(id, (client, now.AddHours(24)));
        return client;
    }

    // VS Code can use resource URIs. Never display a private path or truncate IDs.
    private static string Normalize(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 4096 || id.Any(char.IsControl)) throw InvalidMetadata();
        if (ThreadHosts.ValidId(id) && !id.StartsWith("sha256-", StringComparison.Ordinal)) return id;
        return "sha256-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    }

    public static async Task PrepareClaudeAsync(LocalRpcClient bootstrap)
    {
        using var doc = await JsonDocument.ParseAsync(Console.OpenStandardInput());
        var root = doc.RootElement;
        const string prefix = "mcp__credbroker__";
        var tool = Text(root, "tool_name");
        if (Text(root, "hook_event_name") != "PreToolUse" || !tool.StartsWith(prefix, StringComparison.Ordinal))
            throw InvalidMetadata();
        var session = Text(root, "session_id");
        if (!ThreadHosts.Uuid(session)) throw InvalidMetadata();
        if (root.TryGetProperty("agent_id", out _))
        {
            var agent = Text(root, "agent_id");
            if (!ThreadHosts.ValidId(agent)) throw InvalidMetadata();
            session = Normalize(session + "/agent/" + agent);
        }
        await bootstrap.CallAsync<ClaudeCall>("claude.prepare",
            new ClaudeCall(Text(root, "tool_use_id"), tool[prefix.Length..], session));
    }

    private static string Text(JsonElement obj, string key)
    {
        var value = Single(obj, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString()! : throw InvalidMetadata();
    }

    private static JsonElement Single(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw InvalidMetadata();
        var found = default(JsonElement);
        foreach (var item in obj.EnumerateObject())
        {
            if (!item.NameEquals(key)) continue;
            if (found.ValueKind != JsonValueKind.Undefined) throw InvalidMetadata();
            found = item.Value;
        }
        return found.ValueKind != JsonValueKind.Undefined ? found : throw InvalidMetadata();
    }

    private static McpException InvalidMetadata() =>
        new(-32602, "invalid_thread: Missing, invalid or ambiguous host metadata.");
}
