using System.Text;

namespace CredentialBroker.Infrastructure;

public sealed class BrokerInstanceLock : IDisposable
{
    private readonly FileStream _stream;
    private BrokerInstanceLock(FileStream stream) => _stream = stream;

    public static BrokerInstanceLock Acquire(string home)
    {
        Directory.CreateDirectory(home);
        var path = Path.Combine(home, "broker.lock");

        try
        {
            var stream = new FileStream(
                path,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);

            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            stream.SetLength(0);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true);
            writer.Write($"pid={Environment.ProcessId}\nstarted={DateTimeOffset.UtcNow:O}\n");
            writer.Flush();
            stream.Flush(flushToDisk: true);
            stream.Position = 0;
            return new BrokerInstanceLock(stream);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"Another Credential Broker instance appears to be using CB_HOME '{home}'.", ex);
        }
    }

    public void Dispose() => _stream.Dispose();
}
