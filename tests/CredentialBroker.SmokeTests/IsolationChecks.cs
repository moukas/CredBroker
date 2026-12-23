using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.SmokeTests;

internal static class IsolationChecks
{
    private static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    public static async Task Isolation()
    {
        var runner = new BasicProcessRunner();
        if (OperatingSystem.IsLinux())
        {
            if (!File.Exists("/usr/bin/bwrap") && Environment.GetEnvironmentVariable("CB_REQUIRE_BWRAP") != "1")
                return;
            var marker = Path.GetTempFileName();
            try
            {
                var probe = new ProcessSpec("/bin/sh", null, ["-ec", """
                    test "$PROBE" = synthetic
                    test ! -e "$1"
                    test ! -e /home
                    test ! -e /mnt/c
                    test "$(readlink /proc/self/ns/net)" != "$2"
                    test "$(readlink /proc/self/ns/mnt)" != "$3"
                    seen=false
                    while read -r dev rest; do
                      case "$dev" in lo:) seen=true ;; *:) exit 12 ;; esac
                    done < /proc/net/dev
                    test "$seen" = true
                    grep -Eq '^CapEff:[[:space:]]+0+$' /proc/self/status
                    test "$(pwd)" = /tmp
                    echo private > "$1"
                    echo isolated
                    """, "probe", marker, new FileInfo("/proc/self/ns/net").LinkTarget!,
                        new FileInfo("/proc/self/ns/mnt").LinkTarget!],
                    new Dictionary<string,string> { ["PROBE"] = "synthetic" }, "restricted");
                var run = await runner.RunAsync("linux-isolation", probe);
                Check(run.ExitCode == 0 && run.Stdout.Trim() == "isolated" && new FileInfo(marker).Length == 0,
                    $"Linux isolation failed ({run.ExitCode}) {run.Stderr}");
                var rejected = await runner.RunAsync("linux-unknown", probe with { Isolation = "unknown" });
                Check(rejected.ExitCode != 0, "Unknown isolation silently accepted");
            }
            finally { File.Delete(marker); }
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        var result = await runner.RunAsync("low-integrity", new ProcessSpec(
            Path.Combine(Environment.SystemDirectory,"whoami.exe"), null, ["/groups"], new Dictionary<string,string>(), "restricted"));
        Check(result.ExitCode == 0 && result.Stdout.Contains("S-1-16-4096"), "Child is not running at low integrity");
    }
}
