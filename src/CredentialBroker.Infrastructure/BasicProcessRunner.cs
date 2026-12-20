using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using CredentialBroker.Contracts;
using CredentialBroker.Core;

namespace CredentialBroker.Infrastructure;

/// <summary>
/// Starts a trusted launch shim and establishes platform containment before sending it the
/// target executable or secret environment. Windows uses a kill-on-close Job Object; Unix
/// platforms use a dedicated process group and terminate the group on stop/completion.
/// Unix process groups are lifecycle containment, not a security sandbox or cgroup.
/// </summary>
public sealed class BasicProcessRunner : IProcessRunner
{
    private readonly ConcurrentDictionary<string, RunningProcess> _processes = new(StringComparer.Ordinal);

    public async Task<ProcessResult> RunAsync(
        string executionId,
        ProcessSpec spec,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var shimPath = Path.Combine(AppContext.BaseDirectory, "CredentialBroker.ProcessShim.dll");
        if (!File.Exists(shimPath))
            throw new FileNotFoundException("The broker process-launch shim is missing.", shimPath);

        var entryName = Assembly.GetEntryAssembly()?.GetName().Name
            ?? throw new InvalidOperationException("Unable to identify the broker runtime configuration.");
        var runtimeConfig = Path.Combine(AppContext.BaseDirectory, $"{entryName}.runtimeconfig.json");
        if (!File.Exists(runtimeConfig))
            throw new FileNotFoundException("The broker runtime configuration is missing.", runtimeConfig);

        var shimHost = Path.Combine(AppContext.BaseDirectory, "shim",
            OperatingSystem.IsWindows() ? "CredentialBroker.ProcessShim.exe" : "CredentialBroker.ProcessShim");
        var bundled = File.Exists(shimHost);
        var start = new ProcessStartInfo(bundled ? shimHost : ResolveDotnetHost())
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (!bundled)
        {
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--runtimeconfig");
            start.ArgumentList.Add(runtimeConfig);
            start.ArgumentList.Add(shimPath);
        }
        SetMinimalLauncherEnvironment(start);
        start.Environment["CB_SUPERVISOR_PID"] = Environment.ProcessId.ToString();

        using var job = OperatingSystem.IsWindows() ? WindowsJob.Create() : null;
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException("Unable to start the broker process-launch shim.");

        try
        {
            job?.Assign(process.Handle);
        }
        catch
        {
            TryKillTree(process);
            throw;
        }

        var running = new RunningProcess(process, job);
        _processes[executionId] = running;
        var stdoutTask = ReadLimitedAsync(process.StandardOutput, 256 * 1024);
        var stderrTask = ReadLimitedAsync(process.StandardError, 256 * 1024);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, spec, BrokerJson.Options, cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
            process.StandardInput.Close();

            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Stop(running);
                throw;
            }

            TerminateDescendants(running);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            return new ProcessResult(process.ExitCode, stdout, stderr);
        }
        catch
        {
            Stop(running);
            throw;
        }
        finally
        {
            _processes.TryRemove(executionId, out _);
        }
    }

    public Task StopAsync(string executionId, CancellationToken cancellationToken = default)
    {
        if (_processes.TryGetValue(executionId, out var running))
            Stop(running);
        return Task.CompletedTask;
    }

    private static void Stop(RunningProcess running)
    {
        if (running.Job is not null)
        {
            try { running.Job.Terminate(); }
            catch { TryKillTree(running.Process); }
        }
        else
        {
            try { UnixProcessGroup.Kill(running.Process.Id); } catch { }
            TryKillTree(running.Process);
        }
    }

    private static void TerminateDescendants(RunningProcess running)
    {
        if (running.Job is not null)
        {
            try { running.Job.Terminate(); } catch { }
        }
        else
        {
            try { UnixProcessGroup.Kill(running.Process.Id); } catch { }
        }
    }

    private static async Task<string> ReadLimitedAsync(StreamReader reader, int maxChars)
    {
        var buffer = new char[4096];
        var output = new StringBuilder(Math.Min(maxChars, 16 * 1024));
        var truncated = false;

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory());
            if (read == 0)
                break;

            var remaining = maxChars - output.Length;
            if (remaining > 0)
                output.Append(buffer, 0, Math.Min(remaining, read));
            if (read > remaining)
                truncated = true;
        }

        if (truncated)
            output.AppendLine().Append("[OUTPUT TRUNCATED BY BROKER]");
        return output.ToString();
    }

    private static void SetMinimalLauncherEnvironment(ProcessStartInfo start)
    {
        start.Environment.Clear();
        foreach (var name in new[]
        {
            "PATH", "HOME", "USER", "LOGNAME", "SHELL", "TMPDIR", "DOTNET_ROOT", "DOTNET_ROOT_X64",
            "SystemRoot", "WINDIR", "TEMP", "TMP", "PATHEXT", "COMSPEC"
        })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value))
                start.Environment[name] = value;
        }
    }

    private static string ResolveDotnetHost()
    {
        var configured = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        var current = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(current) &&
            Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return current;

        return OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
    }

    private static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Stop remains best effort if the OS has already reaped the supervisor.
        }
    }

    private sealed record RunningProcess(Process Process, WindowsJob? Job);

    private sealed class WindowsJob : IDisposable
    {
        private const uint KillOnJobClose = 0x00002000;
        private const int JobObjectExtendedLimitInformationClass = 9;
        private readonly SafeJobHandle _handle;

        private WindowsJob(SafeJobHandle handle) => _handle = handle;

        public static WindowsJob Create()
        {
            var handle = Native.CreateJobObject(IntPtr.Zero, null);
            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to create a Windows process job.");

            var limits = new JobObjectExtendedLimitInformation();
            limits.BasicLimitInformation.LimitFlags = KillOnJobClose;
            if (!Native.SetInformationJobObject(
                    handle,
                    JobObjectExtendedLimitInformationClass,
                    ref limits,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Unable to configure the Windows process job.");
            }

            return new WindowsJob(handle);
        }

        public void Assign(IntPtr processHandle)
        {
            if (!Native.AssignProcessToJobObject(_handle, processHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to assign the process launcher to its Windows job.");
        }

        public void Terminate()
        {
            if (!Native.TerminateJobObject(_handle, 1) && Marshal.GetLastWin32Error() != Native.ErrorAccessDenied)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to terminate the Windows process job.");
        }

        public void Dispose() => _handle.Dispose();

        private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private SafeJobHandle() : base(true) { }
            protected override bool ReleaseHandle() => Native.CloseHandle(handle);
        }

        private static class Native
        {
            internal const int ErrorAccessDenied = 5;

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            internal static extern SafeJobHandle CreateJobObject(IntPtr jobAttributes, string? name);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool SetInformationJobObject(
                SafeJobHandle job,
                int informationClass,
                ref JobObjectExtendedLimitInformation information,
                uint informationLength);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool CloseHandle(IntPtr handle);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
    }

    private static class UnixProcessGroup
    {
        private const int SigKill = 9;

        public static void Kill(int processId)
        {
            if (OperatingSystem.IsWindows())
                return;
            _ = Native.kill(-processId, SigKill);
        }

        private static class Native
        {
            [DllImport("libc", SetLastError = true)]
            internal static extern int kill(int processId, int signal);
        }
    }
}
