using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace CredentialBroker.BrokerHost;

// Only invoke the packaged executable. No shell, PATH lookup, password arguments,
// inherited broker secrets, temporary plaintext files or partial decrypt results.
internal static class AgeTool
{
    internal const int Limit = 32 * 1024 * 1024;

    internal static async Task<byte[]> Run(string action, string? password, byte[]? key,
        string[]? recipients, byte[]? data, CancellationToken ct)
    {
        if (data?.Length > Limit || key?.Length > 16384 || password?.Length > 512) throw new InvalidDataException();
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "cb-age.exe" : "cb-age"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        if (OperatingSystem.IsWindows()) info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var child = Process.Start(info) ?? throw new IOException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var stop = timeout.Token.Register(() => { try { child.Kill(true); } catch { } });
        var header = JsonSerializer.SerializeToUtf8Bytes(new { action, password, key, recipients });
        using var output = new MemoryStream();
        try
        {
            var drain = child.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            try
            {
                await using var input = child.StandardInput.BaseStream;
                await input.WriteAsync(header, timeout.Token);
                await input.WriteAsync("\n"u8.ToArray(), timeout.Token);
                if (data != null) await input.WriteAsync(data, timeout.Token);
            }
            finally
            {
                await Task.WhenAll(drain, errors, child.WaitForExitAsync(timeout.Token));
            }
            if (child.ExitCode != 0 || output.Length is 0 or > Limit) throw new InvalidDataException();
            return output.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(header);
            CryptographicOperations.ZeroMemory(output.GetBuffer());
            if (!child.HasExited) child.Kill(true);
        }
    }
}
