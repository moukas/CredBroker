using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CredentialBroker.Core;

public static class ProposalSecrets
{
    private static readonly Regex Key = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Likely = new(@"(?:^|_)(?:PASSWORD|PASSWD|TOKEN|API_?KEY|SECRET|ACCESS_KEY|CONNECTION_STRING)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static bool ValidKey(string name) => Key.IsMatch(name);
    public static bool ValidPolicy(int length, string policy) => length is >= 16 and <= 128 && policy is "standard" or "strong";
    private static BrokerException Invalid() => new("invalid_env", "Select one unambiguous literal variable from a UTF-8 dotenv file.");

    public static string Generate(int length, string policy)
    {
        if (!ValidPolicy(length, policy)) throw new BrokerException("invalid_policy", "Invalid password policy.");
        string[] groups = ["ABCDEFGHIJKLMNOPQRSTUVWXYZ", "abcdefghijklmnopqrstuvwxyz", "0123456789", "!@#$%_-+=."];
        if (policy == "standard") groups = groups[..3];
        var alphabet = string.Concat(groups);
        Span<char> buffer = stackalloc char[length];
        try
        {
            do { RandomNumberGenerator.GetItems(alphabet.AsSpan(), buffer); }
            while (!HasAll(buffer, groups));
            return new string(buffer);
        }
        finally { buffer.Clear(); }
    }

    private static bool HasAll(ReadOnlySpan<char> value, string[] groups)
    {
        foreach (var group in groups) if (value.IndexOfAny(group) < 0) return false;
        return true;
    }

    private static IEnumerable<(string Name, string Value)> Entries(string dotenv)
    {
        if (dotenv.Length > 65536 || dotenv.Contains('\0')) throw Invalid();
        using var reader = new StringReader(dotenv.TrimStart('\uFEFF'));
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var split = line.IndexOf('=');
            if (split <= 0) continue;
            var name = line[..split].Trim();
            var value = line[(split + 1)..].Trim();
            // Never interpret a line inside a quoted multiline value as another assignment.
            if (value.Length > 0 && value[0] is '"' or '\'' && value.IndexOf(value[0], 1) < 0)
                throw Invalid();
            if (ValidKey(name)) yield return (name, value);
        }
    }

    public static string[] Suggestions(string dotenv) => Entries(dotenv)
        .Select(e => e.Name).Where(name => Likely.IsMatch(name)).Distinct(StringComparer.Ordinal).Take(100).ToArray();

    public static string Read(string dotenv, string name)
    {
        if (!ValidKey(name)) throw Invalid();
        var values = Entries(dotenv).Where(entry => entry.Name == name).Take(2).ToArray();
        if (values.Length != 1) throw Invalid();
        var value = values[0].Value;
        if (value.Length == 0 || value.Contains("${") || value.Contains("$(") || value.Contains('\u0060')) throw Invalid();
        if (value[0] is '"' or '\'')
        {
            var end = value.IndexOf(value[0], 1);
            if (end < 2 || (value[(end + 1)..].Trim() is { Length: > 0 } rest && !rest.StartsWith('#'))) throw Invalid();
            if (value[0] == '"' && value.Contains('\\')) throw Invalid();
            value = value[1..end];
        }
        else
        {
            var comment = value.IndexOf(" #", StringComparison.Ordinal);
            if (comment >= 0) value = value[..comment].TrimEnd();
            if (value.Any(char.IsWhiteSpace)) throw Invalid();
        }
        if (string.IsNullOrWhiteSpace(value) || Regex.IsMatch(value, @"\$[A-Za-z_]")) throw Invalid();
        return value;
    }
}
