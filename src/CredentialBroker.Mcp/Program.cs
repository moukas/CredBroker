using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Mcp;
using CredentialBroker.Transport;

var hookFile = args is ["--claude-hook", _, _];
var principal = hookFile ? args[1] : Environment.GetEnvironmentVariable("CB_CLIENT_ID");
if (string.IsNullOrWhiteSpace(principal))
    principal = "local-mcp";

var home = BrokerPaths.ResolveHome();
var tokenPath = hookFile ? args[2] : Environment.GetEnvironmentVariable("CB_CLIENT_TOKEN_FILE");
var clientToken = string.IsNullOrWhiteSpace(tokenPath)
    ? Environment.GetEnvironmentVariable("CB_CLIENT_TOKEN")
    : Path.IsPathFullyQualified(tokenPath) && new FileInfo(tokenPath).Length <= 512
        ? File.ReadAllText(tokenPath).Trim() : throw new InvalidOperationException("Invalid client token file.");
var endpoint = TransportEndpoints.Public(home);
var broker = new LocalRpcClient(endpoint, principal, clientToken);
if (hookFile || args is ["--claude-hook"])
{
    try { await HostThreads.PrepareClaudeAsync(broker); }
    catch
    {
        Console.Error.WriteLine("CredBroker could not verify the Claude Code tool call.");
        Environment.ExitCode = 2;
    }
    return;
}
var host = args switch
{
    [] => null,
    ["--codex-threads"] => "codex",
    ["--host", var id] when ThreadHosts.Supported(id) => id,
    _ => throw new ArgumentException("Expected --host codex|claude|vscode|opencode|copilot|custom.")
};
var threads = host == null ? null : new HostThreads(host, endpoint, principal, broker);
var outputJson = new JsonSerializerOptions(BrokerJson.Options) { WriteIndented = true };

string? line;
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    if (string.IsNullOrWhiteSpace(line))
        continue;

    try
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var method = root.GetProperty("method").GetString() ?? "";

        if (method == "notifications/initialized")
            continue;

        var id = root.TryGetProperty("id", out var idElement) ? idElement.Clone() : default;

        object? result = method switch
        {
            "initialize" => new
            {
                protocolVersion = "2025-11-25",
                capabilities = new { tools = new { listChanged = false } },
                serverInfo = new { name = "credential-broker-prototype", version = "0.3.0-rc.2" },
                instructions = McpToolCatalog.Instructions
            },
            "tools/list" => new { tools = McpToolCatalog.Tools },
            "tools/call" => await HandleToolCallAsync(root,
                threads == null ? broker : await threads.ForCallAsync(root), outputJson),
            "ping" => new { },
            _ => throw new McpException(-32601, $"Method '{method}' not found.")
        };

        if (root.TryGetProperty("id", out _))
            await WriteResponseAsync(id, result);
    }
    catch (McpException ex)
    {
        await WriteErrorAsync(line, ex.Code, ex.Message);
    }
    catch (RpcCallException ex)
    {
        await WriteErrorAsync(line, -32010, $"{ex.Code}: {ex.Message}");
    }
    catch (Exception ex)
    {
        await WriteErrorAsync(line, -32603, ex.Message);
    }
}

static async Task<object> HandleToolCallAsync(
    JsonElement root,
    LocalRpcClient broker,
    JsonSerializerOptions prettyJson)
{
    var parameters = root.TryGetProperty("params", out var p) ? p : default;
    var name = parameters.GetProperty("name").GetString()
        ?? throw new McpException(-32602, "Tool name is required.");
    var args = parameters.TryGetProperty("arguments", out var a) ? a : EmptyObject();
    if (args.ValueKind != JsonValueKind.Object)
        throw new McpException(-32602, "Arguments must be an object.");
    if (name is "process_run" or "access_release")
    {
        var grant = OptionalString(args, "grant_id");
        var consent = OptionalString(args, "consent_id");
        if (string.IsNullOrWhiteSpace(grant) == string.IsNullOrWhiteSpace(consent))
            throw new McpException(-32602, "Supply exactly one grant_id or consent_id.");
        if (name == "process_run" && !string.IsNullOrWhiteSpace(consent)
            && string.IsNullOrWhiteSpace(OptionalString(args, "execution_key")))
            throw new McpException(-32602, "execution_key is required for consent runs.");
    }

    object value = name switch
    {
        "broker_help" => new { instructions = McpToolCatalog.Instructions, tools = McpToolCatalog.Tools, examples = McpToolCatalog.Examples, credentialKinds = CredentialCatalog.Kinds },

        "servers_list" => (await broker.CallAsync<List<ResourceView>>("resources.list"))
            .GroupBy(r => new { r.ServerId, r.Endpoint })
            .Select(g => new { serverId = g.Key.ServerId, endpoint = g.Key.Endpoint,
                aliases = g.SelectMany(r => r.Aliases ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() })
            .ToArray(),

        "profile_find" => FindProfile(await broker.CallAsync<List<ResourceView>>("resources.list"), args),

        "profiles_list" => (await broker.CallAsync<List<ResourceView>>("resources.list"))
            .Where(r => OptionalString(args, "server_id") is not string server || r.ServerId == server)
            .ToArray(),

        "profile_describe" => Describe(await broker.CallAsync<List<ResourceView>>("resources.list"),
            RequiredString(args, "profile_id")),

        "access_list" => await broker.CallAsync<JsonElement>("access.list"),

        "resources_list" =>
            await broker.CallAsync<List<ResourceView>>("resources.list"),

        "session_open" =>
            await broker.CallAsync<OpenSessionOutput>("session.open",
                new OpenSessionInput(
                    RequiredString(args, "project"),
                    OptionalInt(args, "ttl_seconds"))
                { ConversationId = OptionalString(args, "conversation_id") }),

        "access_request" =>
            await broker.CallAsync<AccessRequestOutput>("access.request",
                new AccessRequestInput(
                    RequiredString(args, "session_id"),
                    RequiredString(args, "resource_id"),
                    RequiredStringArray(args, "operations"),
                    RequiredInt(args, "requested_ttl_seconds"),
                    ParseEnum<DeliveryMode>(RequiredString(args, "delivery"), "delivery"),
                    OptionalString(args, "reason"),
                    OptionalString(args, "idempotency_key"))
                { Reusable = OptionalBool(args, "reusable"), Environment = OptionalString(args, "environment") is { } env ? ParseEnum<BrokerEnvironment>(env, "environment") : null }),

        "access_status" =>
            await GetAccessStatusAsync(broker, RequiredString(args, "id")),

        "ssh_execute" => await broker.CallAsync<JsonElement>("ssh.execute",
            new SshExecuteInput(RequiredString(args, "grant_id"))),
        "api_execute" => await broker.CallAsync<JsonElement>("api.execute",
            new ApiExecuteInput(RequiredString(args, "grant_id"))),

        "process_run" =>
            await broker.CallAsync<ProcessRunOutput>("process.run",
                new ProcessRunInput(
                    OptionalString(args, "grant_id") ?? "",
                    OptionalStringArray(args, "additional_arguments"),
                    OptionalStringDictionary(args, "secret_bindings"))
                { ConsentId = OptionalString(args, "consent_id"), ExecutionKey = OptionalString(args, "execution_key") }),

        "execution_status" =>
            await broker.CallAsync<ExecutionRecordView>("execution.status",
                new ExecutionStatusInput(RequiredString(args, "execution_id"))),

        "env_suggest" => args.EnumerateObject().Any()
            ? throw new McpException(-32602, "No arguments allowed.")
            : await broker.CallAsync<JsonElement>("env.suggest"),
        "credential_propose" => await broker.CallAsync<ProposalStatus>("credential.propose", ReadProposal(args)),
        "credential_change_status" => await broker.CallAsync<ProposalStatus>("credential.change.status",
            new AccessStatusInput(RequiredString(args, "request_id"))),

        "secret_generate" =>
            await broker.CallAsync<SecretGenerateOutput>("secret.generate",
                new SecretGenerateInput(
                    RequiredString(args, "session_id"),
                    RequiredString(args, "run_id"),
                    RequiredString(args, "name"),
                    OptionalInt(args, "ttl_seconds"))),

        "access_release" =>
            await broker.CallAsync<SimpleStatusOutput>("access.release",
                new ReleaseGrantInput(OptionalString(args, "grant_id") ?? RequiredString(args, "consent_id"))),

        "session_close" =>
            await broker.CallAsync<SimpleStatusOutput>("session.close",
                new CloseSessionInput(RequiredString(args, "session_id"))),

        _ => throw new McpException(-32602, $"Unknown tool '{name}'.")
    };

    var text = JsonSerializer.Serialize(value, prettyJson);
    return new
    {
        content = new[] { new { type = "text", text } },
        isError = false
    };
}

static CredentialProposal ReadProposal(JsonElement args)
{
    foreach (var filter in args.EnumerateObject())
        if (filter.Name is not ("session_id" or "source" or "resource_id" or "service" or "name" or "environment"
            or "credential_kind" or "env_key" or "model_exposed" or "length" or "policy" or "purpose" or "file_name" or "line" or "column" or "char_count") ||
            filter.Name is not ("model_exposed" or "length" or "line" or "column" or "char_count") && (filter.Value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(filter.Value.GetString())))
            throw new McpException(-32602, "Unknown or invalid proposal field. Never send a secret, path or command.");
    var environment = OptionalString(args, "environment");
    return new(RequiredString(args, "session_id"), RequiredString(args, "source"),
        OptionalString(args, "resource_id"), OptionalString(args, "service"), OptionalString(args, "name"),
        environment == null ? null : ParseEnum<BrokerEnvironment>(environment, "environment"),
        OptionalString(args, "credential_kind"), OptionalString(args, "env_key"), OptionalBool(args, "model_exposed"),
        args.TryGetProperty("length", out _) ? RequiredInt(args, "length") : 24,
        OptionalString(args, "policy") ?? "strong", OptionalString(args, "purpose"),
        args.EnumerateObject().Any(x => x.Name is "file_name" or "line" or "column" or "char_count")
            ? new ProjectSelection(RequiredString(args, "file_name"), RequiredInt(args, "line"),
                RequiredInt(args, "column"), RequiredInt(args, "char_count")) : null);
}

static object FindProfile(List<ResourceView> profiles, JsonElement args)
{
    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static bool MatchesEndpoint(ResourceView profile, string query)
    {
        if (!Uri.TryCreate(profile.Endpoint, UriKind.Absolute, out var endpoint)) return false;
        if (Same(endpoint.Host, query) || Same(endpoint.Authority, query)) return true;
        return Uri.TryCreate(query, UriKind.Absolute, out var url) &&
            url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0 &&
            url.Scheme == endpoint.Scheme && Same(url.Authority, endpoint.Authority) &&
            url.AbsolutePath.TrimEnd('/') == endpoint.AbsolutePath.TrimEnd('/');
    }

    foreach (var filter in args.EnumerateObject())
        if (filter.Name is not ("service" or "name" or "environment" or "credential_kind" or "permissions") ||
            filter.Name != "permissions" && (filter.Value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(filter.Value.GetString())))
            throw new McpException(-32602, "Unknown or empty profile filter.");
    var query = RequiredString(args, "service").Trim();
    var environment = OptionalString(args, "environment")?.Trim();
    var label = OptionalString(args, "name")?.Trim();
    var kind = OptionalString(args, "credential_kind")?.Trim();
    if (args.TryGetProperty("permissions", out var scopes) && (scopes.ValueKind != JsonValueKind.Array ||
        scopes.GetArrayLength() == 0 || scopes.EnumerateArray().Any(s => s.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(s.GetString()))))
        throw new McpException(-32602, "permissions must be a non-empty array of scopes.");
    var required = OptionalStringArray(args, "permissions") ?? [];
    // Resolve service aliases across the paired client's visible inventory only. A host or URL
    // remains scoped to its exact endpoint, even if a service spans multiple deployments.
    var services = profiles.Where(p => Same(p.ServerId, query) || p.Aliases?.Any(a => Same(a, query)) == true)
        .Select(p => p.ServerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var matches = profiles.Where(p => (services.Contains(p.ServerId) || MatchesEndpoint(p, query)) &&
        (environment == null || Same(p.Environment.ToString(), environment)) &&
        (label == null || Same(p.DisplayName, label)) && (kind == null || Same(p.CredentialKind, kind)) &&
        required.All(scope => p.Permissions?.Contains(scope.Trim(), StringComparer.Ordinal) == true)).ToArray();
    return new
    {
        status = matches.Length switch { 0 => "not_found", 1 => "unique", _ => "ambiguous" },
        resource_id = matches.Length == 1 ? matches[0].Id : null,
        candidates = matches.Select(p => new { service = p.ServerId, name = p.DisplayName, p.Endpoint, p.Environment,
            p.CredentialKind, p.Permissions, p.Purpose, p.Aliases, p.ApprovalMode, p.CheckOnly, p.RequiresMigration, p.CredentialStatus, p.CredentialExpiresAt, p.ProcessExecutionImplemented })
    };
}

static ResourceView Describe(List<ResourceView> profiles, string id)
{
    var exact = profiles.FirstOrDefault(r => r.Id == id);
    if (exact != null) return exact;
    var matches = profiles.Where(r => r.ProfileId == id).ToArray();
    return matches.Length == 1 ? matches[0] :
        throw new McpException(-32602, "Unknown or ambiguous profile. Use the unique resource id from profiles_list.");
}

static async Task<JsonElement> GetAccessStatusAsync(LocalRpcClient broker, string id)
{
    var status = await broker.CallAsync<JsonElement>("access.status", new AccessStatusInput(id));
    if (!status.TryGetProperty("state", out var state) || state.GetString() != "Approved"
        || !status.TryGetProperty("id", out var requestId) || !id.StartsWith("req_", StringComparison.Ordinal))
        return status;

    var inventory = await broker.CallAsync<AccessInventory>("access.list");
    var grant = inventory.Grants.FirstOrDefault(g => g.RequestId == requestId.GetString());
    if (grant is null) return status;
    var fields = status.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    fields[grant.IsConsent ? "consentId" : "grantId"] = JsonSerializer.SerializeToElement(grant.Id);
    fields["expiresAt"] = JsonSerializer.SerializeToElement(grant.ExpiresAt, BrokerJson.Options);
    return JsonSerializer.SerializeToElement(fields, BrokerJson.Options);
}

static async Task WriteResponseAsync(JsonElement id, object? result)
{
    var envelope = new { jsonrpc = "2.0", id, result };
    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(envelope, BrokerJson.Options));
    await Console.Out.FlushAsync();
}

static async Task WriteErrorAsync(string raw, int code, string message)
{
    JsonElement? id = null;
    try
    {
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.TryGetProperty("id", out var idElement))
            id = idElement.Clone();
    }
    catch
    {
    }

    var envelope = new
    {
        jsonrpc = "2.0",
        id,
        error = new { code, message }
    };
    await Console.Out.WriteLineAsync(JsonSerializer.Serialize(envelope, BrokerJson.Options));
    await Console.Out.FlushAsync();
}

static JsonElement EmptyObject() => JsonDocument.Parse("{}").RootElement.Clone();

static string RequiredString(JsonElement obj, string name)
{
    if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
        throw new McpException(-32602, $"'{name}' is required.");
    return value.GetString()!;
}

static string? OptionalString(JsonElement obj, string name) =>
    obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        ? value.GetString()
        : null;

static bool OptionalBool(JsonElement obj, string name)
{
    if (!obj.TryGetProperty(name, out var value)) return false;
    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        throw new McpException(-32602, $"'{name}' must be a boolean.");
    return value.GetBoolean();
}

static int RequiredInt(JsonElement obj, string name)
{
    if (!obj.TryGetProperty(name, out var value) || !value.TryGetInt32(out var result))
        throw new McpException(-32602, $"'{name}' must be an integer.");
    return result;
}

static int? OptionalInt(JsonElement obj, string name) =>
    obj.TryGetProperty(name, out var value) && value.TryGetInt32(out var result)
        ? result
        : null;

static IReadOnlyList<string> RequiredStringArray(JsonElement obj, string name)
{
    if (!obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
        throw new McpException(-32602, $"'{name}' must be an array.");

    return value.EnumerateArray()
        .Select(x => x.GetString() ?? throw new McpException(-32602, $"'{name}' must contain strings."))
        .ToArray();
}

static IReadOnlyList<string>? OptionalStringArray(JsonElement obj, string name)
{
    if (!obj.TryGetProperty(name, out var value))
        return null;
    if (value.ValueKind != JsonValueKind.Array)
        throw new McpException(-32602, $"'{name}' must be an array.");

    return value.EnumerateArray()
        .Select(x => x.GetString() ?? throw new McpException(-32602, $"'{name}' must contain strings."))
        .ToArray();
}

static IReadOnlyDictionary<string, string>? OptionalStringDictionary(JsonElement obj, string name)
{
    if (!obj.TryGetProperty(name, out var value))
        return null;
    if (value.ValueKind != JsonValueKind.Object)
        throw new McpException(-32602, $"'{name}' must be an object.");

    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var prop in value.EnumerateObject())
    {
        if (prop.Value.ValueKind != JsonValueKind.String)
            throw new McpException(-32602, $"'{name}' values must be strings.");
        result[prop.Name] = prop.Value.GetString()!;
    }

    return result;
}

static T ParseEnum<T>(string value, string field) where T : struct, Enum =>
    Enum.TryParse<T>(value, ignoreCase: true, out var parsed)
        ? parsed
        : throw new McpException(-32602, $"Invalid '{field}' value '{value}'.");

sealed class McpException : Exception
{
    public McpException(int code, string message) : base(message) => Code = code;
    public int Code { get; }
}
