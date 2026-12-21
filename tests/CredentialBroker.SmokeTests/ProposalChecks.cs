using CredentialBroker.Core;

namespace CredentialBroker.SmokeTests;

internal static class ProposalChecks
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (BrokerException) { return; }
        throw new InvalidOperationException("Expected the proposal secret input to be rejected.");
    }

    public static Task Run()
    {
        foreach (var policy in new[] { "standard", "strong" })
        foreach (var length in new[] { 16, 32, 128 })
        {
            var value = ProposalSecrets.Generate(length, policy);
            Check(value.Length == length && value.Any(char.IsAsciiLetterUpper) && value.Any(char.IsAsciiLetterLower) &&
                value.Any(char.IsAsciiDigit), "Generated secret lacks the requested length or character classes.");
            if (policy == "standard")
                Check(value.All(char.IsAsciiLetterOrDigit), "Standard secret contains a non-alphanumeric character.");
            else
                Check(value.Any(c => char.IsAscii(c) && !char.IsAsciiLetterOrDigit(c) && !char.IsWhiteSpace(c)),
                    "Strong secret lacks a symbol.");
            Check(value != ProposalSecrets.Generate(length, policy), "Repeated generation returned the same secret.");
        }
        foreach (var length in new[] { 0, 15, 129, int.MaxValue })
            Reject(() => ProposalSecrets.Generate(length, "standard"));
        Reject(() => ProposalSecrets.Generate(32, "unknown"));
        Reject(() => ProposalSecrets.Generate(32, ""));

        Reject(() => ProposalSecrets.Suggestions("CONFIG='first\nPRIVATE_TOKEN=second\nlast'"));
        Reject(() => ProposalSecrets.Read("CONFIG='first\nPRIVATE_TOKEN=second\nlast'", "PRIVATE_TOKEN"));
        const string dotenv = "# sample\r\nPLAIN=literal-value\r\nQUOTED=\" value # with spaces \"\r\nSINGLE=' single # value '\r\n";
        Check(ProposalSecrets.Read(dotenv, "PLAIN") == "literal-value", "Unquoted literal changed.");
        Check(ProposalSecrets.Read(dotenv, "QUOTED") == " value # with spaces ", "Double-quoted literal changed.");
        Check(ProposalSecrets.Read(dotenv, "SINGLE") == " single # value ", "Single-quoted literal changed.");
        Reject(() => ProposalSecrets.Read(dotenv, "MISSING"));
        Reject(() => ProposalSecrets.Read("TOKEN=one\nTOKEN=two\n", "TOKEN"));
        foreach (var expression in new[] { "$OTHER", "${OTHER}", "$(echo expanded)", "\"${OTHER}\"" })
            Reject(() => ProposalSecrets.Read("TOKEN=" + expression + "\n", "TOKEN"));

        const string candidates = "APP_PASSWORD=one\nSERVICE_TOKEN=two\nCLOUD_API_KEY=three\nCLIENT_SECRET=four\n" +
            "HOST=PASSWORD\nNOT_A_TOKENIZED_NAME=five\n";
        var names = ProposalSecrets.Suggestions(candidates);
        Check(names.Length == 4 && names.ToHashSet(StringComparer.Ordinal).SetEquals(
            ["APP_PASSWORD", "SERVICE_TOKEN", "CLOUD_API_KEY", "CLIENT_SECRET"]), "Suggestions included values or missed candidate names.");
        return Task.CompletedTask;
    }
}
