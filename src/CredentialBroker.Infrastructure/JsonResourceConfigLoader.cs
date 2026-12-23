using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.Infrastructure;

public sealed class JsonResourceRegistry : IResourceRegistry
{
    private readonly IReadOnlyList<ResourceDefinition> _resources;
    private readonly Dictionary<string, ResourceDefinition> _byId;

    public JsonResourceRegistry(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Resource registry not found.", path);

        var json = File.ReadAllText(path);
        _resources = JsonSerializer.Deserialize<List<ResourceDefinition>>(json, BrokerJson.Options)
            ?? throw new InvalidOperationException("Resource registry is empty or invalid.");

        _byId = _resources.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        Validate();
    }

    public IReadOnlyList<ResourceDefinition> List() => _resources;

    public ResourceDefinition? Find(string id) =>
        _byId.TryGetValue(id, out var resource) ? resource : null;

    private void Validate()
    {
        var profiles = new HashSet<(string, BrokerEnvironment, string)>();
        foreach (var r in _resources)
        {
            if (r.Aliases is { Length: > 16 } || r.Aliases?.Any(a => string.IsNullOrWhiteSpace(a) ||
                    a.Length > 100 || a.Any(char.IsControl) || a != a.Trim()) == true ||
                r.Purpose is { Length: > 320 } || r.Purpose?.Any(char.IsControl) == true)
                throw new BrokerException("invalid_discovery", "Check public aliases and purpose.");
            if (!Enum.IsDefined(r.Environment) || !Enum.IsDefined(r.ApprovalMode))
                throw new InvalidOperationException("Unknown environment or approval mode.");
            if (string.IsNullOrWhiteSpace(r.Id))
                throw new InvalidOperationException("Resource ID cannot be empty.");
            if (!profiles.Add((r.ServerId ?? r.Id.Split('/')[0], r.Environment, r.ProfileId ?? r.Id)) ||
                r.MaxTtlSeconds is <= 0 || r.AllowedClients is null || r.Permissions is null ||
                (r.Endpoint != null && (!Uri.TryCreate(r.Endpoint, UriKind.Absolute, out var endpoint) ||
                endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0)))
                throw new InvalidOperationException($"Invalid or duplicate profile '{r.Id}'.");
            if (r.AllowedOperations.Count == 0)
                throw new InvalidOperationException($"Resource '{r.Id}' has no operations.");
            if (r.AllowedDeliveries.Count == 0)
                throw new InvalidOperationException($"Resource '{r.Id}' has no deliveries.");

            ApiProfiles.Validate(r);
            if (r.ProcessProfile is not null &&
                !r.AllowedDeliveries.Contains(DeliveryMode.ProcessEnv))
                throw new InvalidOperationException($"Resource '{r.Id}' has a process profile but ProcessEnv is not allowed.");

            if (r.AllowedDeliveries.Contains(DeliveryMode.ProcessEnv) && r.ProcessProfile is null)
                throw new InvalidOperationException($"Resource '{r.Id}' allows ProcessEnv but has no process profile.");

            if (r.ProcessProfile is { } profile)
            {
                if (profile.Isolation is not (null or "restricted"))
                    throw new InvalidOperationException("Unknown process isolation mode.");
                TypedCredentials.ValidateProfile(r);
                if (profile.Platforms.Count == 0)
                    throw new InvalidOperationException($"Resource '{r.Id}' process profile has no platform launch definitions.");

                var allowedPlatforms = new HashSet<string>([ "windows", "linux", "macos", "default" ], StringComparer.OrdinalIgnoreCase);
                foreach (var platform in profile.Platforms)
                {
                    if (profile.ScriptMode != null)
                        TrustedScript.Validate(profile, platform.Value);
                    else if (profile.StaticSecretBindings.Keys.Concat(profile.AllowedDynamicEnvironmentVariables)
                        .Any(k => k.StartsWith("CB_SCRIPT_", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("Reserved script bindings require an approved script mode.");
                    if (!allowedPlatforms.Contains(platform.Key))
                        throw new InvalidOperationException($"Resource '{r.Id}' uses unknown process platform '{platform.Key}'.");
                    if (string.IsNullOrWhiteSpace(platform.Value.Executable))
                        throw new InvalidOperationException($"Resource '{r.Id}' has an empty executable for '{platform.Key}'.");
                }

                foreach (var variable in profile.AllowedDynamicEnvironmentVariables.Concat(profile.StaticSecretBindings.Keys))
                {
                    if (!IsEnvironmentVariableName(variable))
                        throw new InvalidOperationException($"Resource '{r.Id}' has invalid environment variable name '{variable}'.");
                }
            }
        }
    }

    private static bool IsEnvironmentVariableName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('=') || value.Contains('\0'))
            return false;
        return !value.Any(char.IsWhiteSpace);
    }
}
