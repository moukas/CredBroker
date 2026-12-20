using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.Infrastructure;

/// <summary>Atomic, secret-free snapshot for sessions and access-request recovery.</summary>
public sealed class JsonBrokerStateStore : IBrokerStateStore
{
    private const int CurrentSchemaVersion = 2;
    private const long MaxStateFileBytes = 16 * 1024 * 1024;
    private readonly string _path;

    public JsonBrokerStateStore(string home)
    {
        var directory = Path.Combine(home, "state");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _path = Path.Combine(directory, "broker-state.json");
    }

    public BrokerPersistentState Load()
    {
        if (!File.Exists(_path))
            return new BrokerPersistentState(
                CurrentSchemaVersion,
                Array.Empty<SessionRecord>(),
                Array.Empty<AccessRequestRecord>(),
                new Dictionary<string, string>(StringComparer.Ordinal));

        var info = new FileInfo(_path);
        if (info.Length <= 0 || info.Length > MaxStateFileBytes)
            throw new InvalidDataException("Persistent broker state has an invalid file size.");

        var state = JsonSerializer.Deserialize<BrokerPersistentState>(File.ReadAllText(_path), BrokerJson.Options)
            ?? throw new InvalidDataException("Persistent broker state is invalid.");
        if (state.SchemaVersion != CurrentSchemaVersion || state.Sessions is null || state.Requests is null || state.IdempotencyIndex is null)
            throw new InvalidDataException("Persistent broker state has an unsupported schema.");

        return state;
    }

    public void Save(BrokerPersistentState state)
    {
        if (state.SchemaVersion != CurrentSchemaVersion)
            throw new InvalidOperationException("Refusing to write an unsupported broker state schema.");

        var bytes = JsonSerializer.SerializeToUtf8Bytes(state, BrokerJson.Options);
        if (bytes.Length > MaxStateFileBytes)
            throw new IOException("Persistent broker state exceeded its size limit.");

        var temporaryPath = _path + ".tmp";
        using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        RestrictFilePermissions(temporaryPath);
        File.Move(temporaryPath, _path, overwrite: true);
        RestrictFilePermissions(_path);
    }

    private static void RestrictFilePermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
