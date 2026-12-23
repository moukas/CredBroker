using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

using var parentDeathSignal = OperatingSystem.IsLinux()
    ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        UnixNative.KillOwnProcessGroup();
    })
    : null;

if (!OperatingSystem.IsWindows())
{
    // Establish a process group before reading a command. The broker can then terminate
    // the complete workload group even if the registered process forks descendants.
    if (UnixNative.setpgid(0, 0) != 0)
        return 126;

    if (OperatingSystem.IsLinux())
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable("CB_SUPERVISOR_PID"), out var expectedParentId) ||
            UnixNative.prctl(1, (nuint)15, 0, 0, 0) != 0 || UnixNative.getppid() != expectedParentId)
        {
            UnixNative.KillOwnProcessGroup();
            return 125;
        }
    }
}

try
{
    var spec = await JsonSerializer.DeserializeAsync<ProcessSpec>(Console.OpenStandardInput(), BrokerJson.Options)
        ?? throw new InvalidDataException("Process launch request is empty.");

    var start = new ProcessStartInfo
    {
        FileName = spec.Executable,
        WorkingDirectory = spec.WorkingDirectory ?? Path.GetTempPath(),
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };

    foreach (var argument in spec.Arguments)
        start.ArgumentList.Add(argument);

    start.Environment.Clear();
    foreach (var name in new[]
    {
        "PATH", "HOME", "USER", "LOGNAME", "SHELL", "TMPDIR",
        "SystemRoot", "WINDIR", "TEMP", "TMP", "PATHEXT", "COMSPEC"
    })
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(value))
            start.Environment[name] = value;
    }

    foreach (var pair in spec.Environment)
        start.Environment[pair.Key] = pair.Value;

    if (spec.Isolation != null)
    {
        if (spec.Isolation != "restricted") return 126;
        RestrictedLaunch.Apply(start);
    }
    using var process = new Process { StartInfo = start };
    if (!process.Start())
        return 126;
    process.StandardInput.Close();

    var stdout = process.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput());
    var stderr = process.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
    await process.WaitForExitAsync();
    var outputCopy = Task.WhenAll(stdout, stderr);
    if (await Task.WhenAny(outputCopy, Task.Delay(TimeSpan.FromMilliseconds(150))) == outputCopy)
        await outputCopy;
    else
        _ = outputCopy.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    return process.ExitCode;
}
catch (Exception ex)
{
    await Console.Error.WriteLineAsync($"Process launcher failed: {ex.GetType().Name}");
    return 126;
}

internal static class UnixNative
{
    [DllImport("libc", SetLastError = true)]
    internal static extern int setpgid(int pid, int pgid);

    [DllImport("libc", SetLastError = true)]
    internal static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [DllImport("libc")]
    internal static extern int getppid();

    [DllImport("libc")]
    internal static extern int getpgrp();

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int processId, int signal);

    internal static void KillOwnProcessGroup() => _ = kill(-getpgrp(), 9);
}
