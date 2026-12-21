namespace CredentialBroker.Transport;

public enum LocalTransportKind
{
    NamedPipe,
    UnixDomainSocket
}

public sealed record LocalTransportEndpoint(LocalTransportKind Kind, string Address)
{
    public string? PinPath { get; init; }
    public bool IsAdmin { get; init; }
    internal volatile byte[]? LocalPin;
    public override string ToString() => $"{Kind}:{Address}";
}

public static class TransportEndpoints
{
    public static LocalTransportEndpoint Public(string home) => Resolve(home, admin: false);
    public static LocalTransportEndpoint Admin(string home) => Resolve(home, admin: true);

    private static LocalTransportEndpoint Resolve(string home, bool admin)
    {
        if (OperatingSystem.IsWindows())
        {
            var prefix = admin ? "credential-broker-admin-v2" : "credential-broker-v2";
            var instance = Environment.GetEnvironmentVariable("CB_PIPE_INSTANCE");
            if (!string.IsNullOrEmpty(instance))
                prefix += "-" + Guid.ParseExact(instance, "N").ToString("N");
            return new LocalTransportEndpoint(LocalTransportKind.NamedPipe, prefix) { IsAdmin = admin, PinPath = Path.Combine(home, prefix + ".pin") };
        }

        var configured = Environment.GetEnvironmentVariable("CB_RUNTIME_DIR");
        var baseDir = !string.IsNullOrWhiteSpace(configured)
            ? configured
            : Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Path.Combine(home, "run");

        var runtimeDir = Path.Combine(baseDir, "credential-broker");
        Directory.CreateDirectory(runtimeDir);
        File.SetUnixFileMode(runtimeDir,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var name = admin ? "admin-v2.sock" : "public-v2.sock";
        var path = Path.Combine(runtimeDir, name);
        if (path.Length > 100)
            throw new PathTooLongException(
                $"Unix socket path is too long: '{path}'. Set CB_RUNTIME_DIR to a shorter private directory.");

        return new LocalTransportEndpoint(LocalTransportKind.UnixDomainSocket, path) { IsAdmin = admin, PinPath = path + ".pin" };
    }
}
