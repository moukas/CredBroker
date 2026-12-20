using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public static class TrustedScript
{
    public static string Validate(ProcessProfileDefinition profile, ProcessLaunchDefinition launch)
    {
        string[] required = profile.ScriptMode switch
        {
            "Token" => ["CB_SCRIPT_TOKEN"],
            "Credential" => ["CB_SCRIPT_USERNAME", "CB_SCRIPT_PASSWORD"],
            _ => throw new BrokerException("invalid_mode", "Unsupported PowerShell delivery mode.")
        };
        var args = launch.FixedArguments;
        if (profile.AllowAdditionalArguments || profile.AllowedDynamicEnvironmentVariables.Count != 0 ||
            (profile.CredentialReference == null && !required.ToHashSet(StringComparer.Ordinal).SetEquals(profile.StaticSecretBindings.Keys)) ||
            launch.ScriptSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
            args.Count != 4 || !args.Take(3).SequenceEqual(["-NoProfile", "-NonInteractive", "-File"]) ||
            !args[3].EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) ||
            !Absolute(args[3]) || !Absolute(launch.Executable) ||
            launch.Executable.Replace((char)92, '/').Split('/').Last().ToLowerInvariant() is not ("pwsh" or "pwsh.exe"))
            throw new BrokerException("invalid_script", "Use a pinned PowerShell script, fixed arguments and static credentials.");
        return args[3];
    }

    private static bool Absolute(string path) => path.StartsWith('/') ||
        (path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == 92 || path[2] == '/'));
}
