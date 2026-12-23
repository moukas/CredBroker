using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.BrokerHost;

public sealed partial class AdminSettings
{
    static BrokerException InvalidAccess() => new("invalid_access", "Check the profile fields and approval mode.");

    public async Task<SimpleStatusOutput> CreateAsync(BrokerRuntime runtime, CreateAccessInput input, CancellationToken ct,
        string? origin = null, Action? checkSession = null)
    {
        static bool Valid(string s, int max) => !string.IsNullOrWhiteSpace(s) && s.Length <= max &&
            s == s.Trim() && !s.Any(char.IsControl);
        var kind = CredentialCatalog.Kinds.SingleOrDefault(k => k.Kind == input.CredentialKind);
        if (kind == null || input.Connector == null && input.Ssh == null && !CredentialCatalog.AllowsProcess(kind.Kind) || !Valid(input.Server, 100) || input.Server.Contains('/') ||
            !Valid(input.DisplayName, 120) || !Valid(input.ClientId, 80) ||
            !Enum.IsDefined(input.Environment) || !Enum.IsDefined(input.ApprovalMode) ||
            input.Environment == BrokerEnvironment.Prod && input.ApprovalMode == ApprovalMode.Auto ||
            input.Environment == BrokerEnvironment.ProdAdmin && input.ApprovalMode != ApprovalMode.Identity ||
            input.TtlSeconds is < 60 or > 2592000 || input.Permissions.Length > 20 ||
            input.Permissions.Any(p => !Valid(p, 100)) || input.Arguments.Length > 32 ||
            input.Arguments.Any(a => !Valid(a, 1024))) throw InvalidAccess();
        if (input.Ssh != null && (input.Connector != null || input.ApprovalMode != ApprovalMode.Identity) ||
            input.Restricted && input.Executable == null) throw InvalidAccess();
        var endpoint = input.Endpoint;
        if (endpoint != null && !endpoint.Contains("://")) endpoint = (input.Ssh != null ? "ssh://" : "https://") + endpoint;
        if (endpoint != null && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            !Valid(endpoint, 512) || endpoint.Contains('\\') || endpoint.Any(char.IsWhiteSpace))) throw InvalidAccess();

        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        ProcessLaunchDefinition? launch = null;
        if (input.Connector != null || input.Ssh != null)
        {
            if (input.Executable != null || input.Arguments.Length != 0) throw InvalidAccess();
        }
        else if (input.Executable is { } exe)
        {
            if (!Valid(exe, 1024) || !Path.IsPathFullyQualified(exe) ||
                OperatingSystem.IsWindows() && (exe.StartsWith(@"\\") || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) ||
                !File.Exists(exe) || !OperatingSystem.IsWindows() && (File.GetUnixFileMode(exe) &
                    (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                throw new BrokerException("invalid_program", "Choose a local executable.");
            launch = new() { Executable = exe, FixedArguments = input.Arguments };
        }
        else
        {
            if (input.Arguments.Length != 0) throw InvalidAccess();
            // The command uses only broker-owned catalog names, never user-supplied values.
            var variables = kind.Fields.Where(f => !f.Optional).Select(f => f.EnvironmentVariable);
            launch = OperatingSystem.IsWindows()
                ? new() { Executable = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                    FixedArguments = ["-NoProfile", "-NonInteractive", "-Command",
                        "if (" + string.Join(" -and ", variables.Select(v => "$env:" + v)) + ") { exit 0 } else { exit 1 }"] }
                : new() { Executable = "/bin/sh", FixedArguments = ["-c",
                    string.Join(" && ", variables.Select(v => "[ -n \"$" + v + "\" ]"))] };
        }

        await _writer.WaitAsync(ct);
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var current = Current();
            var server = input.Server;
            foreach (var r in new JsonResourceRegistry(path).List())
            {
                var name = r.ServerId ?? r.Id.Split('/')[0];
                if (!name.Equals(server, StringComparison.OrdinalIgnoreCase)) continue;
                server = name;
                if (r.Environment == input.Environment && r.DisplayName.Equals(input.DisplayName, StringComparison.OrdinalIgnoreCase))
                    throw new BrokerException("duplicate_access", "Profile name already exists.");
            }
            var key = Guid.NewGuid().ToString("N");
            var reference = "vault/" + Guid.NewGuid().ToString("N");
            var profile = new ResourceDefinition
            {
                Id = "access/" + key, ServerId = server, Endpoint = endpoint, ProfileId = key,
                Aliases = input.Aliases?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                Purpose = input.Purpose, CheckOnly = input.Connector == null && input.Ssh == null && input.Executable == null,
                DisplayName = input.DisplayName, Environment = input.Environment, ApprovalMode = input.ApprovalMode,
                CredentialKind = kind.Kind, Permissions = input.Permissions, AllowedClients = [input.ClientId],
                AllowedDeliveries = input.Ssh != null ? [DeliveryMode.SshBroker] : input.Connector == null ? [DeliveryMode.ProcessEnv] : [DeliveryMode.ApiConnector],
                AllowedOperations = [input.Ssh != null ? (input.Ssh.Command == null ? "ssh.agent" : "ssh.exec") : input.Connector?.Operation ?? "process.run"],
                Ssh = input.Ssh is { } ssh ? new(reference, ssh.User, ssh.Fingerprint, ssh.Command) : null,
                Api = input.Connector is { } c ? new(reference, c.Target, c.TokenEndpoint, c.ClientId, c.Scope, c.RevocationEndpoint) : null,
                ProcessProfile = launch == null ? null : new() { CredentialReference = reference, Isolation = input.Restricted ? "restricted" : null,
                    Platforms = new Dictionary<string, ProcessLaunchDefinition> { [platform] = launch } }
            };
            var json = JsonNode.Parse(current.Json)!.AsArray();
            json.Add(JsonSerializer.SerializeToNode(profile, BrokerJson.Options));
            var text = json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            if (text.Length > 256000) throw InvalidAccess();
            await File.WriteAllTextAsync(stage, text, ct);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var next = new JsonResourceRegistry(stage);
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            var securityRevision = runtime.Security.Revision;
            await runtime.AuthorizeRegistryEditAsync(digest, ct, input.Ssh != null || input.Connector != null || !_enabled && input.Executable != null, profile);
            await runtime.AddProfileAsync(next, profile.Id, new(reference, kind.Kind, input.Fields, input.ClientId, input.TtlSeconds, ExpiresAt: input.ExpiresAt), () =>
            {
                if (current.Revision != Current().Revision)
                    throw new BrokerException("stale_registry", "Reload the registry.");
                File.Replace(stage, path, path + ".previous");
            }, ct, origin, () =>
            {
                if (securityRevision != runtime.Security.Revision)
                    throw new BrokerException("stale_security", "Security preferences changed.");
                checkSession?.Invoke();
            });
            return new(true, profile.Id);
        }
        finally
        {
            _writer.Release();
            File.Delete(stage);
        }
    }
}
