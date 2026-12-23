using static CredentialBroker.Contracts.UiLanguage;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CredentialBroker.Core;

namespace CredentialBroker.BrokerHost;

internal sealed class SystemIdentityVerifier : IIdentityVerifier
{
    private static string Clean(string text) => new(text.Where(c =>
        !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).Take(100).ToArray());

    public async Task<bool> VerifyAsync(IdentityChallenge challenge, CancellationToken ct)
    {
        var scope = challenge.Reusable ? $"{T("Konverzace")} {Clean(challenge.ConversationId ?? "")}" : T("Jednorázově");
        var message = challenge.Operations is ["backup.authorize"] ? $"CredBroker • {challenge.ResourceId}"
            : challenge.Operations is ["security.verify"] ? $"CredBroker • {Clean(challenge.ResourceId)}"
            : challenge.Operations is [var op] && op.StartsWith("vault.", StringComparison.Ordinal) && challenge.TtlSeconds == 0
            ? $"{T("CredBroker • Trezor")} • {op} • {Clean(challenge.ResourceId)} • {challenge.Environment}"
            : challenge.Operations is ["access.create"] && challenge.TtlSeconds == 0
            ? $"{T("CredBroker • Přidat program pro")} {Clean(challenge.Client)} • {challenge.Environment}\n" +
              $"{Clean(challenge.Workload ?? "")} • {Clean(challenge.ResourceId)}\n{challenge.RequestId}"
            : challenge.Operations is ["registry.replace"] && challenge.TtlSeconds == 0
            ? $"{T("CredBroker • Změna registru chráněných profilů")} • {challenge.RequestId}"
            : $"CredBroker • {challenge.Environment} • {Clean(challenge.ResourceId)}\n" +
            $"{scope}, {challenge.TtlSeconds} s • {Clean(string.Join(", ", challenge.Operations))}\n" +
            (challenge.Operations is ["teamcity.builds.latest" or "jira.issue.status" or "ssh.exec" or "ssh.agent"]
                ? Clean(challenge.Workload ?? "") + "\n" : "") +
            $"{Clean(challenge.Client)} • {Clean(challenge.RequestId)}";
        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                if (!await WindowsHello.IsAvailableAsync(ct))
                    throw new InvalidOperationException("Windows Hello is not available.");
                return await WindowsHello.VerifyAsync(message, ct);
            }
            if (OperatingSystem.IsLinux()) return await CheckLinuxAsync(message, ct);
            if (OperatingSystem.IsMacOS())
            {
                var swift = Tool("/usr/bin/swift", "-");
                swift.Environment["CRED_APPROVAL"] = message;
                return await RunAsync(swift, MacPrompt, ct) == 0;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Console.Error.WriteLine($"Identity verification unavailable ({ex.GetType().Name})."); }
        throw new BrokerException("identity_unavailable", "No OS verifier available. Check the interactive desktop and its configuration.");
    }

    [DllImport("libc")] private static extern uint getuid();

    private static async Task<bool> CheckLinuxAsync(string message, CancellationToken ct)
    {
        const string action = "org.credbroker.verify";
        var stat = await File.ReadAllTextAsync("/proc/self/stat", ct);
        var started = stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19];
        var uid = getuid();
        if (uid == 0 || !File.Exists($"/usr/share/polkit-1/actions/{action}.policy"))
            throw new InvalidOperationException("Run as a desktop user with the CredBroker polkit action installed.");
        var subject = $"{Environment.ProcessId},{started},{uid}";
        ProcessStartInfo Check() => Tool("/usr/bin/pkcheck", "--action-id", action, "--process", subject,
            "--detail", "request", message);
        // Reject a policy that grants access silently, including an already cached authorization.
        // pkcheck returns 2 when authentication requires user interaction.
        if (await RunAsync(Check(), null, ct) != 2) return false;
        var interactive = Check();
        interactive.ArgumentList.Add("--allow-user-interaction");
        return await RunAsync(interactive, null, ct) switch
        {
            0 => true,
            1 or 3 => false,
            _ => throw new InvalidOperationException("No polkit authentication agent available.")
        };
    }

    private static ProcessStartInfo Tool(string path, params string[] args)
    {
        var info = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardInput = true };
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin";
        foreach (var key in new[] { "HOME", "LANG", "USER", "TMPDIR", "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS" })
            if (Environment.GetEnvironmentVariable(key) is { } value) info.Environment[key] = value;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private static async Task<int> RunAsync(ProcessStartInfo info, string? source, CancellationToken ct)
    {
        using var process = Process.Start(info) ?? throw new InvalidOperationException();
        try
        {
            if (source != null) await process.StandardInput.WriteAsync(source.AsMemory(), ct);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }

    private const string MacPrompt = """
        import Dispatch
        import Foundation
        import LocalAuthentication
        let context = LAContext()
        context.touchIDAuthenticationAllowableReuseDuration = 0
        guard let message = ProcessInfo.processInfo.environment["CRED_APPROVAL"],
              context.canEvaluatePolicy(.deviceOwnerAuthentication, error: nil) else { exit(2) }
        context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: message) { ok, _ in
            exit(ok ? 0 : 1)
        }
        dispatchMain()
        """;
}
