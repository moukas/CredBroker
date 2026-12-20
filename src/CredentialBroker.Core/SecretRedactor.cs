namespace CredentialBroker.Core;

public static class SecretRedactor
{
    public static string Redact(string input, IEnumerable<string> secretValues)
    {
        if (string.IsNullOrEmpty(input))
            return input;

        var result = input;
        foreach (var secret in secretValues.Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length))
        {
            result = result.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        }

        return result;
    }
}
