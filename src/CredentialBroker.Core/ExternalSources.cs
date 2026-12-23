using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

// Admin-owned binding outside the MCP-editable profile. An external credential may only
// be sent to the exact approved endpoint, operation, target, client and environment.
public sealed record ExternalBinding(string Provider, string ResourceId, string Endpoint,
    BrokerEnvironment Environment, string ClientId, string Operation, string Target, string Reference,
    string? VaultUrl = null, string? Executable = null, string? Sha256 = null, string[]? Arguments = null);

public sealed class ExternalSources
{
    private readonly Dictionary<string,ExternalBinding> _bindings;
    private readonly string? _vaultToken;
    public ExternalSources(Dictionary<string,ExternalBinding> bindings, string? vaultToken = null)
    {
        _bindings = new(bindings, StringComparer.Ordinal);
        _vaultToken = vaultToken;
    }

    public static ExternalSources Load(string home)
    {
        var path = Path.Combine(home, "external-sources.json");
        var token = Environment.GetEnvironmentVariable("CB_HASHICORP_TOKEN");
        Environment.SetEnvironmentVariable("CB_HASHICORP_TOKEN", null);
        return new(File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string,ExternalBinding>>(File.ReadAllBytes(path), BrokerJson.Options)
                ?? throw new InvalidDataException("Invalid external sources.")
            : new(), token);
    }

    internal ExternalBinding Require(ResourceDefinition resource)
    {
        if (resource.Api is not { ExternalSource: { } source } api || resource.CredentialKind != "Token" ||
            !_bindings.TryGetValue(source, out var b) || b.Provider is not ("hashicorp-kv2" or "vaulter-cli") ||
            resource.AllowedClients is not [var client] || client != b.ClientId ||
            resource.AllowedOperations is not [var op] || op != b.Operation || b.Target != api.Target ||
            b.ResourceId != resource.Id || b.Endpoint != resource.Endpoint || b.Environment != resource.Environment ||
            b.Reference != api.CredentialReference || b.Provider == "hashicorp-kv2" && string.IsNullOrEmpty(_vaultToken))
            throw new BrokerException("external_binding_denied", "Missing or mismatched external source binding.");
        return b;
    }

    internal async Task<string> ReadAsync(ResourceDefinition resource, HttpClient http, CancellationToken ct)
    {
        var b = Require(resource);
        string? value;
        if (b.Provider == "hashicorp-kv2")
        {
            if (!Uri.TryCreate(b.VaultUrl, UriKind.Absolute, out var url) || url.Scheme != "https" ||
                url.UserInfo != "" || url.Query != "" || url.Fragment != "" ||
                b.Reference.Split('/').Any(s => s is "" or "." or ".." || s.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))))
                throw new InvalidDataException();
            using var request = new HttpRequestMessage(HttpMethod.Get, b.VaultUrl!.TrimEnd('/') + "/" + b.Reference);
            request.Headers.Add("X-Vault-Token", _vaultToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw new InvalidDataException();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct),
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            value = doc.RootElement.GetProperty("data").GetProperty("data").GetProperty("token").GetString();
        }
        else value = await RunCli(b, ct);
        if (string.IsNullOrWhiteSpace(value) || value.Length > 16384 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new InvalidDataException();
        return value;
    }

    private static async Task<string> RunCli(ExternalBinding b, CancellationToken ct)
    {
        if (b.Executable == null || !Path.IsPathFullyQualified(b.Executable) ||
            OperatingSystem.IsWindows() && (b.Executable.StartsWith(@"\\") || !b.Executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) ||
            b.Arguments is not { Length: > 0 and <= 16 } args || !args.Contains("{reference}") ||
            b.Reference.StartsWith('-') || b.Reference.Any(char.IsControl))
            throw new InvalidDataException();
        using var file = File.OpenRead(b.Executable);
        if (!Convert.ToHexString(await SHA256.HashDataAsync(file, ct)).Equals(b.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        var info = new ProcessStartInfo(b.Executable)
        {
            WorkingDirectory = Path.GetDirectoryName(b.Executable)!, CreateNoWindow = true,
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "XDG_RUNTIME_DIR" })
            if (Environment.GetEnvironmentVariable(key) is { } v) info.Environment[key] = v;
        foreach (var arg in args) info.ArgumentList.Add(arg == "{reference}" ? b.Reference : arg);
        using var proc = Process.Start(info) ?? throw new IOException();
        proc.StandardInput.Close();
        using var cancel = ct.Register(() => { try { proc.Kill(true); } catch { } });
        var buffer = new byte[16387];
        try
        {
            var errors = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            var n = await proc.StandardOutput.BaseStream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
            if (n == buffer.Length) throw new InvalidDataException();
            await Task.WhenAll(proc.WaitForExitAsync(ct), errors);
            if (proc.ExitCode != 0) throw new IOException();
            return new UTF8Encoding(false, true).GetString(buffer, 0, n).TrimEnd('\r','\n');
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            if (!proc.HasExited) { try { proc.Kill(true); } catch { } }
        }
    }
}
