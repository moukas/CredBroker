namespace CredentialBroker.Transport;

public static class LocalLaunch
{
    public static string? AdminToken()
    {
        var token = Environment.GetEnvironmentVariable("CB_ADMIN_STDIN") == "1"
            ? Console.ReadLine() : Environment.GetEnvironmentVariable("CB_ADMIN_TOKEN");
        Environment.SetEnvironmentVariable("CB_ADMIN_STDIN", null);
        Environment.SetEnvironmentVariable("CB_ADMIN_TOKEN", null);
        return token;
    }
}
