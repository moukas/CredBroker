using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class RestrictedLaunch
{
    internal static void Apply(ProcessStartInfo start)
    {
        if (!Path.IsPathFullyQualified(start.FileName)) throw new InvalidDataException();
        foreach (var name in new[] { "HOME", "USER", "LOGNAME", "SHELL", "TMPDIR", "TEMP", "TMP", "COMSPEC", "PATHEXT" })
            start.Environment.Remove(name);
        if (OperatingSystem.IsWindows())
        {
            if (start.FileName.StartsWith(@"\\") || !start.FileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            start.Environment["PATH"] = Environment.SystemDirectory;
            // Drop this disposable shim before it creates the child. Low integrity limits
            // writes to ordinary desktop objects, but does not prevent reads or networking.
            if (!OpenProcessToken(GetCurrentProcess(), 0x0080 | 0x0008, out var token))
                throw new UnauthorizedAccessException();
            using (token)
            {
                if (!ConvertStringSidToSid("S-1-16-4096", out var sid)) throw new UnauthorizedAccessException();
                try
                {
                    var label = new Label { Sid = sid, Attributes = 0x20 };
                    if (!SetTokenInformation(token, 25, ref label, Marshal.SizeOf<Label>() + GetLengthSid(sid)))
                        throw new UnauthorizedAccessException();
                }
                finally { LocalFree(sid); }
            }
            return;
        }

        start.Environment["PATH"] = "/usr/bin:/bin";
        var target = start.FileName;
        var arguments = start.ArgumentList.ToArray();
        start.ArgumentList.Clear();
        if (OperatingSystem.IsLinux())
        {
            start.FileName = "/usr/bin/bwrap";
            foreach (var arg in new[] { "--unshare-all", "--die-with-parent", "--cap-drop", "ALL",
                "--ro-bind", "/usr", "/usr", "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp",
                "--chdir", "/tmp" }) start.ArgumentList.Add(arg);
            foreach (var path in new[] { "/bin", "/lib", "/lib64", "/sbin" })
            {
                if (!Directory.Exists(path)) continue;
                start.ArgumentList.Add("--ro-bind");
                start.ArgumentList.Add(path);
                start.ArgumentList.Add(path);
            }
            start.ArgumentList.Add("--");
        }
        else if (OperatingSystem.IsMacOS())
        {
            start.FileName = "/usr/bin/sandbox-exec";
            start.ArgumentList.Add("-p");
            start.ArgumentList.Add("""
                (version 1)
                (deny default)
                (allow process-exec process-fork sysctl-read)
                (allow file-read* (subpath "/usr") (subpath "/System") (subpath "/bin")
                                  (subpath "/sbin") (literal "/dev/null") (literal "/dev/urandom"))
                (allow file-write* (literal "/dev/null"))
                """);
        }
        else throw new PlatformNotSupportedException();
        start.ArgumentList.Add(target);
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Label { public IntPtr Sid; public uint Attributes; }
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, int access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] private static extern bool ConvertStringSidToSid(string value, out IntPtr sid);
    [DllImport("advapi32.dll")] private static extern int GetLengthSid(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int type, ref Label label, int size);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
