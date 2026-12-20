namespace CredentialBroker.Transport;

public static class BrokerPaths
{
    public static string ResolveHome()
    {
        var configured = Environment.GetEnvironmentVariable("CB_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);

        if (OperatingSystem.IsWindows())
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CredentialBroker");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", "CredentialBroker");

        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        return !string.IsNullOrWhiteSpace(xdg)
            ? Path.Combine(xdg, "credential-broker")
            : Path.Combine(home, ".local", "share", "credential-broker");
    }
}
