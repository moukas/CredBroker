using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CredentialBroker.Transport;

public sealed record LocalPeerIdentity(
    string Platform,
    string UserIdentity,
    int? ProcessId)
{
    public string StablePrefix => $"{Platform}:{UserIdentity}";
}

internal static class LocalPeerIdentityProvider
{
    public static LocalPeerIdentity FromNamedPipe(NamedPipeServerStream pipe)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        var name = pipe.GetImpersonationUserName();
        if (string.IsNullOrWhiteSpace(name))
            throw new IOException("Unable to derive the Named Pipe client identity.");

        string stableIdentity;
        try
        {
            stableIdentity = new NTAccount(name)
                .Translate(typeof(SecurityIdentifier))
                .Value
                ?? throw new IOException("Windows returned an empty SID for the Named Pipe client.");
        }
        catch (IdentityNotMappedException ex)
        {
            throw new IOException("Unable to resolve the Named Pipe client account to a stable SID.", ex);
        }

        int? pid = null;
        try
        {
            if (GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var rawPid))
                pid = checked((int)rawPid);
        }
        catch
        {
        }

        return new LocalPeerIdentity("windows", $"sid:{stableIdentity}", pid);
    }

    public static LocalPeerIdentity FromUnixSocket(Socket socket)
    {
        if (OperatingSystem.IsLinux())
        {
            var fd = socket.Handle.ToInt32();
            var cred = new UCred();
            var len = (uint)Marshal.SizeOf<UCred>();
            var rc = getsockopt(fd, SolSocket, SoPeerCred, ref cred, ref len);
            if (rc != 0)
                throw new IOException($"getsockopt(SO_PEERCRED) failed with errno {Marshal.GetLastWin32Error()}.");

            return new LocalPeerIdentity("linux", $"uid:{cred.uid}", cred.pid);
        }

        if (OperatingSystem.IsMacOS())
        {
            var fd = socket.Handle.ToInt32();
            if (getpeereid(fd, out var euid, out var egid) != 0)
                throw new IOException($"getpeereid failed with errno {Marshal.GetLastWin32Error()}.");

            return new LocalPeerIdentity("macos", $"uid:{euid}:gid:{egid}", null);
        }

        return new LocalPeerIdentity("unix", $"user:{Environment.UserName}", null);
    }

    public static string BindPrincipal(LocalPeerIdentity peer, string claimedClientId)
    {
        if (string.IsNullOrWhiteSpace(claimedClientId) || claimedClientId.Length > 80 ||
            claimedClientId.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-')))
            throw new InvalidDataException("Invalid local client ID.");

        return $"{peer.StablePrefix}|client:{claimedClientId}";
    }

    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    [StructLayout(LayoutKind.Sequential)]
    private struct UCred
    {
        public int pid;
        public uint uid;
        public uint gid;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int socket, int level, int optionName, ref UCred optionValue, ref uint optionLength);

    [DllImport("libc", SetLastError = true)]
    private static extern int getpeereid(int socket, out uint euid, out uint egid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);
}
