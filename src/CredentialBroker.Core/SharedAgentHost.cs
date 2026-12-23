using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.Core;

// The helper owns the key. Clients can send only framed agent requests, never
// a helper header, a connection id or another client's disconnect message.
internal sealed class SharedAgentHost : IDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Process _helper;
    private readonly SemaphoreSlim _exchange = new(1,1);
    private readonly Func<bool,Task> _check;
    private readonly string _name = "cb-agent-" + Guid.NewGuid().ToString("N");
    private Socket? _listener;
    private NamedPipeServerStream? _pipe;
    private string? _directory;
    private uint _id;
    internal string Endpoint { get; private set; } = "";

    internal SharedAgentHost(CancellationTokenSource stop, Func<bool,Task> check)
    {
        _stop = stop;
        _check = check;
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "cb-ssh.exe" : "cb-ssh"))
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add("--agent");
        info.Environment.Clear();
        if (OperatingSystem.IsWindows()) info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        _helper = Process.Start(info) ?? throw new IOException();
        _ = _helper.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    private NamedPipeServerStream NewPipe() => new(_name, PipeDirection.InOut, 10, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    internal async Task OpenAsync(SshProfile ssh, Dictionary<string,string> fields, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var header = JsonSerializer.SerializeToUtf8Bytes(new { ssh.User, ssh.Fingerprint,
            PrivateKey = fields["privateKey"], Passphrase = fields.GetValueOrDefault("passphrase") });
        try { await WriteFrame(_helper.StandardInput.BaseStream, header, limit.Token); }
        finally { CryptographicOperations.ZeroMemory(header); }
        var ready = new byte[1];
        await _helper.StandardOutput.BaseStream.ReadExactlyAsync(ready, limit.Token);
        if (ready[0] != 6) throw new InvalidDataException();
        if (OperatingSystem.IsWindows())
        {
            _pipe = NewPipe();
            Endpoint = @"\\.\pipe\" + _name;
        }
        else
        {
            _directory = Directory.CreateTempSubdirectory("cb-agent-").FullName;
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Endpoint = Path.Combine(_directory, "agent.sock");
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(Endpoint));
            File.SetUnixFileMode(Endpoint, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _listener.Listen(8);
        }
    }

    internal async Task ServeAsync()
    {
        var ct = _stop.Token;
        var connections = new List<Task>();
        using var stop = ct.Register(() => { try { _helper.Kill(true); } catch { } });
        var exited = _helper.WaitForExitAsync();
        _ = exited.ContinueWith(_ => { try { _stop.Cancel(); } catch (ObjectDisposedException) { } }, TaskScheduler.Default);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                connections.RemoveAll(x => x.IsCompleted);
                if (connections.Count >= 8) { await Task.WhenAny(connections).WaitAsync(ct); continue; }
                Stream client;
                if (_pipe != null)
                {
                    await _pipe.WaitForConnectionAsync(ct);
                    client = _pipe;
                    _pipe = NewPipe();
                }
                else client = new NetworkStream(await _listener!.AcceptAsync(ct), ownsSocket:true);
                connections.Add(ServeClient(client, ++_id, ct));
            }
        }
        finally
        {
            _stop.Cancel();
            await Task.WhenAll(connections);
        }
    }

    private async Task ServeClient(Stream stream, uint id, CancellationToken ct)
    {
        using (stream)
        using (var idle = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(30));
                    var packet = await ReadFrame(stream, idle.Token);
                    if (packet[0] is not (11 or 13 or 27)) { await WriteFrame(stream, new byte[]{5}, idle.Token); continue; }
                    await _check(false);
                    var reply = await Exchange(id, packet, ct);
                    await _check(reply[0] == 14);
                    await WriteFrame(stream, reply, idle.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or InvalidDataException) { }
            catch { _stop.Cancel(); }
            finally
            {
                if (!ct.IsCancellationRequested)
                    try { await Exchange(id, [], ct); } catch { _stop.Cancel(); }
            }
        }
    }

    private async Task<byte[]> Exchange(uint id, byte[] packet, CancellationToken ct)
    {
        await _exchange.WaitAsync(ct);
        try
        {
            var input = _helper.StandardInput.BaseStream;
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes,id);
            await input.WriteAsync(bytes,ct);
            await WriteFrame(input,packet,ct);
            return await ReadFrame(_helper.StandardOutput.BaseStream,ct);
        }
        catch { _stop.Cancel(); throw; }
        finally { _exchange.Release(); }
    }

    private static async Task<byte[]> ReadFrame(Stream stream, CancellationToken ct)
    {
        var length = new byte[4];
        await stream.ReadExactlyAsync(length,ct);
        int n = BinaryPrimitives.ReadInt32BigEndian(length);
        if (n is < 1 or > 65536) throw new InvalidDataException();
        var data = new byte[n];
        await stream.ReadExactlyAsync(data,ct);
        return data;
    }

    private static async Task WriteFrame(Stream stream, byte[] data, CancellationToken ct)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length,data.Length);
        await stream.WriteAsync(length,ct);
        await stream.WriteAsync(data,ct);
        await stream.FlushAsync(ct);
    }

    public void Dispose()
    {
        _pipe?.Dispose();
        _listener?.Dispose();
        try { _helper.Kill(true); } catch { }
        _helper.Dispose();
        _exchange.Dispose();
        if (_directory != null)
        {
            try { if (Endpoint.Length > 0) File.Delete(Endpoint); Directory.Delete(_directory); }
            catch (IOException) { }
        }
    }
}
