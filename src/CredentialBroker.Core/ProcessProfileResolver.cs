using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

public static class ProcessProfileResolver
{
    public static ProcessLaunchDefinition Resolve(ProcessProfileDefinition profile)
    {
        var platform = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "macos"
            : "default";

        if (profile.Platforms.TryGetValue(platform, out var exact))
            return exact;
        if (profile.Platforms.TryGetValue("default", out var fallback))
            return fallback;

        throw new BrokerException(
            "platform_not_supported",
            $"Process profile does not define a launch configuration for '{platform}'.");
    }
}
