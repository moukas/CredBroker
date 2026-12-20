using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.Infrastructure;

public sealed class JsonlAuditSink : IAuditSink
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonlAuditSink(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "audit.jsonl");
    }

    public async Task WriteAsync(AuditEvent evt, CancellationToken cancellationToken = default)
    {
        var line = JsonSerializer.Serialize(evt, BrokerJson.Options);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await File.AppendAllTextAsync(_path, line + Environment.NewLine, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }
}
