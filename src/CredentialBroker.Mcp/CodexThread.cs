using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Transport;

namespace CredentialBroker.Mcp;

// The stdio read loop dispatches serially. Pin one host thread per process.
// Never expose either capability to the model, including via broker_help.
internal sealed class CodexThread(LocalTransportEndpoint endpoint, string principal, LocalRpcClient host)
{
    private string? pinned;
    private LocalRpcClient? scoped;

    public async Task<LocalRpcClient> ForCallAsync(JsonElement root)
    {
        var parameters = Single(root, "params");
        if (Single(parameters, "name").GetString() == "broker_help") return host;
        var id = Single(Single(parameters, "_meta"), "threadId");
        if (id.ValueKind != JsonValueKind.String || id.GetString() is not string thread ||
            !Guid.TryParseExact(thread, "D", out var guid) || guid == Guid.Empty || guid.ToString("D") != thread)
            throw InvalidMetadata();
        if (pinned != null && pinned != thread)
            throw new McpException(-32602, "thread_mismatch: Start a separate MCP process for this thread.");
        if (scoped != null) return scoped;

        var binding = await host.CallAsync<PairClientOutput>("codex.thread.open", new CodexThreadInput(thread));
        pinned = thread;
        return scoped = new LocalRpcClient(endpoint, principal, binding.ClientToken);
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
        new(-32602, "invalid_thread: Codex must supply a unique params._meta.threadId.");
}
