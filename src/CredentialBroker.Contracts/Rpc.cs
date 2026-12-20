using System.Text.Json;

namespace CredentialBroker.Contracts;

public sealed record RpcRequest(
    string Id,
    string Method,
    string PrincipalId,
    JsonElement Payload,
    string? ClientToken = null,
    string? AdminToken = null);

public sealed record RpcError(string Code, string Message);

public sealed record RpcResponse(
    string Id,
    bool Ok,
    JsonElement? Result,
    RpcError? Error);

public static class BrokerJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    public static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, Options);
}
