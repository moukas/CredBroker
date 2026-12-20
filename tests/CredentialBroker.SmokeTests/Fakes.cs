using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.SmokeTests;

internal sealed class FakeRegistry : IResourceRegistry
{
    private readonly List<ResourceDefinition> _resources =
    [
        new ResourceDefinition
        {
            Id = "local/demo/env-check",
            DisplayName = "Local demo",
            Environment = BrokerEnvironment.LocalTest,
            AllowedOperations = [ "process.run" ],
            AllowedDeliveries = [ DeliveryMode.ProcessEnv ],
            ApprovalMode = ApprovalMode.Auto,
            ProcessProfile = new ProcessProfileDefinition
            {
                Platforms = new Dictionary<string, ProcessLaunchDefinition>(StringComparer.OrdinalIgnoreCase)
                {
                    ["default"] = new ProcessLaunchDefinition { Executable = "fake.exe", FixedArguments = [] }
                },
                AllowAdditionalArguments = false,
                AllowedDynamicEnvironmentVariables = [ "DEMO_SECRET" ]
            }
        },
        new ResourceDefinition
        {
            Id = "ghes/dev/project-a",
            DisplayName = "GHES dev",
            Environment = BrokerEnvironment.Dev,
            AllowedOperations = [ "process.run" ],
            AllowedDeliveries = [ DeliveryMode.ProcessEnv ],
            ApprovalMode = ApprovalMode.Auto,
            ProcessProfile = new ProcessProfileDefinition
            {
                Platforms = new Dictionary<string, ProcessLaunchDefinition>(StringComparer.OrdinalIgnoreCase)
                {
                    ["default"] = new ProcessLaunchDefinition { Executable = "fake.exe", FixedArguments = [] }
                },
                AllowAdditionalArguments = false
            }
        },
        new ResourceDefinition
        {
            Id = "artifactory/prod/releases-reader",
            DisplayName = "Artifactory prod",
            Environment = BrokerEnvironment.Prod,
            AllowedOperations = [ "artifact.read" ],
            AllowedDeliveries = [ DeliveryMode.ApiConnector ],
            ApprovalMode = ApprovalMode.Manual
        }
    ];

    public IReadOnlyList<ResourceDefinition> List() => _resources;
    public ResourceDefinition? Find(string id) =>
        _resources.FirstOrDefault(r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
}

internal sealed class SingleResourceRegistry(ResourceDefinition resource) : IResourceRegistry
{
    public IReadOnlyList<ResourceDefinition> List() => [resource];
    public ResourceDefinition? Find(string id) =>
        string.Equals(resource.Id, id, StringComparison.OrdinalIgnoreCase) ? resource : null;
}

internal sealed class MutableResourceRegistry(ResourceDefinition resource) : IResourceRegistry
{
    public ResourceDefinition? Current { get; set; } = resource;
    public IReadOnlyList<ResourceDefinition> List() => Current is null ? [] : [Current];
    public ResourceDefinition? Find(string id) =>
        string.Equals(Current?.Id, id, StringComparison.OrdinalIgnoreCase) ? Current : null;
}

internal sealed class MemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, (SecretMetadata Metadata, string Value)> _values = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task PutAsync(SecretMetadata metadata, string plaintext, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            _values[metadata.Reference] = (metadata, plaintext);
        return Task.CompletedTask;
    }

    public Task PutIfAbsentAsync(SecretMetadata metadata, string plaintext, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_values.ContainsKey(metadata.Reference))
                throw new BrokerException("secret_exists", $"Secret reference '{metadata.Reference}' already exists.");
            _values.Add(metadata.Reference, (metadata, plaintext));
        }
        return Task.CompletedTask;
    }

    public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_values.TryGetValue(reference, out var value))
                throw new InvalidOperationException("Missing fake secret.");
            return Task.FromResult(value.Value);
        }
    }

    public Task<SecretMetadata?> GetMetadataAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult(_values.TryGetValue(reference, out var value) ? value.Metadata : null);
    }

    public Task DeleteAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            _values.Remove(reference);
        return Task.CompletedTask;
    }

    public string GetPlaintext(string reference)
    {
        lock (_gate)
            return _values[reference].Value;
    }
}

internal sealed class CaptureProcessRunner : IProcessRunner
{
    public IReadOnlyDictionary<string, string>? LastEnvironment { get; private set; }

    public Task<ProcessResult> RunAsync(string executionId, ProcessSpec spec, CancellationToken cancellationToken = default)
    {
        LastEnvironment = spec.Environment;
        var secret = spec.Environment.TryGetValue("DEMO_SECRET", out var value) ? value : "missing";
        return Task.FromResult(new ProcessResult(0, $"secret:{secret}", ""));
    }

    public Task StopAsync(string executionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

internal sealed class MemoryAuditSink : IAuditSink
{
    public List<AuditEvent> Events { get; } = [];
    public Task WriteAsync(AuditEvent evt, CancellationToken cancellationToken = default)
    {
        lock (Events) Events.Add(evt);
        return Task.CompletedTask;
    }
}

internal sealed class MutableTimeProvider : TimeProvider
{
    public DateTimeOffset Current { get; set; } = DateTimeOffset.Parse("2026-09-28T12:00:00Z");
    public override DateTimeOffset GetUtcNow() => Current;
}

internal sealed class TestKeyProtector : IKeyProtector
{
    private static readonly byte[] Mask = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    public string Name => "test-xor";

    public byte[] Protect(ReadOnlySpan<byte> plaintext) => Transform(plaintext);
    public byte[] Unprotect(ReadOnlySpan<byte> protectedData) => Transform(protectedData);

    private static byte[] Transform(ReadOnlySpan<byte> input)
    {
        var output = input.ToArray();
        for (var i = 0; i < output.Length; i++)
            output[i] ^= Mask[i % Mask.Length];
        return output;
    }
}
