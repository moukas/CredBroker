using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.BrokerHost;

public sealed class SecurityFile(string home)
{
    private readonly string _path = Path.Combine(home, "security.json");
    public SecurityPreferences Load()
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(_path));
            var obj = json.RootElement;
            var missing = JsonSerializer.SerializeToElement(new SecurityPreferences(), BrokerJson.Options)
                .EnumerateObject().Any(p => !obj.TryGetProperty(p.Name, out _));
            if (!missing && obj.Deserialize<SecurityPreferences>(BrokerJson.Options) is { } prefs && prefs.Valid())
                return prefs;
            throw new InvalidDataException("Invalid security settings. Restore security.json.");
        }
        catch (FileNotFoundException) { return new(); }
    }

    public void Save(SecurityPreferences prefs)
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(prefs, BrokerJson.Options));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, _path, true);
        }
        finally { File.Delete(temp); }
    }

    public static async Task<SecurityStatus> Status(SecurityPreferences prefs, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            bool available;
            try { available = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && await WindowsHello.IsAvailableAsync(ct); }
            catch { available = false; }
            return new(prefs, "Windows Hello", available);
        }
        if (OperatingSystem.IsMacOS())
            return new(prefs, CredentialBroker.Contracts.UiLanguage.T("Touch ID nebo heslo"), File.Exists("/usr/bin/swift") ? null : false);
        return new(prefs, "Polkit / PAM", File.Exists("/usr/bin/pkcheck") &&
            File.Exists("/usr/share/polkit-1/actions/org.credbroker.verify.policy") ? null : false);
    }
}
