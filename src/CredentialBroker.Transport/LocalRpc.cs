using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;

namespace CredentialBroker.Transport;

public sealed class LocalRpcClient
{
    private readonly LocalTransportEndpoint _endpoint;
    private readonly string _principalId;
    private readonly string? _clientToken;
    private readonly string? _adminToken;

    public LocalRpcClient(
        LocalTransportEndpoint endpoint,
        string principalId,
        string? clientToken = null,
        string? adminToken = null)
    {
        _endpoint = endpoint;
        _principalId = principalId;
        _clientToken = clientToken;
        _adminToken = adminToken;
    }

    public async Task<T> CallAsync<T>(
        string method,
        object? payload = null,
        CancellationToken cancellationToken = default)
    {
        await using var transport = await ConnectAsync(cancellationToken);
        await using var stream = await LocalTls.Connect(transport, _endpoint, _adminToken, cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

        var request = new RpcRequest(
            Guid.NewGuid().ToString("N"),
            method,
            _principalId,
            BrokerJson.ToElement(payload ?? new { }),
            _clientToken,
            _adminToken);

        await writer.WriteLineAsync(JsonSerializer.Serialize(request, BrokerJson.Options));
        var responseLine = await reader.ReadLineAsync(cancellationToken);
        if (responseLine is null)
            throw new IOException("Broker closed the local transport without a response.");

        var response = JsonSerializer.Deserialize<RpcResponse>(responseLine, BrokerJson.Options)
            ?? throw new IOException("Invalid broker response.");

        if (!response.Ok)
            throw new RpcCallException(
                response.Error?.Code ?? "rpc_error",
                response.Error?.Message ?? "Broker request failed.");

        if (response.Result is null)
            throw new IOException("Broker returned no result.");

        if (typeof(T) == typeof(JsonElement))
            return (T)(object)response.Result.Value.Clone();

        return response.Result.Value.Deserialize<T>(BrokerJson.Options)
            ?? throw new IOException("Broker returned an invalid result.");
    }

    private async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        if (_endpoint.Kind == LocalTransportKind.NamedPipe)
        {
            var pipe = new NamedPipeClientStream(
                ".",
                _endpoint.Address,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(5000, cancellationToken);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(_endpoint.Address), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

public sealed class LocalRpcServer
{
    private readonly LocalTransportEndpoint _endpoint;
    private readonly Func<RpcRequest, CancellationToken, Task<object?>> _handler;

    public LocalRpcServer(
        LocalTransportEndpoint endpoint,
        Func<RpcRequest, CancellationToken, Task<object?>> handler, string? adminToken = null)
    {
        _endpoint = endpoint;
        _handler = handler;
        _admin = adminToken;
    }

    private readonly string? _admin;
    private SslStreamCertificateContext? _context;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (_endpoint.Kind == LocalTransportKind.UnixDomainSocket)
            Directory.CreateDirectory(Path.GetDirectoryName(_endpoint.Address)!);
        using var cert = LocalTls.Create(_endpoint, _admin);
        try
        {
            _context = SslStreamCertificateContext.Create(cert, null, offline: true);
            if (_endpoint.Kind == LocalTransportKind.NamedPipe) await RunNamedPipeAsync(cancellationToken);
            else await RunUnixSocketAsync(cancellationToken);
        }
        finally { LocalTls.DeleteKey(cert); }
    }

    private async Task RunNamedPipeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var server = new NamedPipeServerStream(
                _endpoint.Address,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            try
            {
                await server.WaitForConnectionAsync(cancellationToken);
            }
            catch
            {
                server.Dispose();
                throw;
            }

            var peer = LocalPeerIdentityProvider.FromNamedPipe(server);
            _ = Task.Run(() => HandleClientAsync(server, peer, cancellationToken), CancellationToken.None);
        }
    }

    private async Task RunUnixSocketAsync(CancellationToken cancellationToken)
    {
        var path = _endpoint.Address;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        TryDeleteSocket(path);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        SetOwnerOnlyPermissions(path);
        listener.Listen(64);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Socket accepted;
                try
                {
                    accepted = await listener.AcceptAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                var peer = LocalPeerIdentityProvider.FromUnixSocket(accepted);
                var stream = new NetworkStream(accepted, ownsSocket: true);
                _ = Task.Run(() => HandleClientAsync(stream, peer, cancellationToken), CancellationToken.None);
            }
        }
        finally
        {
            TryDeleteSocket(path);
        }
    }

    private async Task HandleClientAsync(Stream stream, LocalPeerIdentity peer, CancellationToken cancellationToken)
    {
        await using var ownedStream = stream;
        await using var secure = new SslStream(stream, true);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                ServerCertificateContext = _context, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                AllowRenegotiation = false, AllowTlsResume = false
            }, deadline.Token);
            await ReadRequestAsync(secure, peer, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException) { }
    }

    private async Task ReadRequestAsync(Stream stream, LocalPeerIdentity peer, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null)
                break;

            RpcResponse response;
            try
            {
                var request = JsonSerializer.Deserialize<RpcRequest>(line, BrokerJson.Options)
                    ?? throw new InvalidDataException("Invalid RPC request.");

                request = request with
                {
                    PrincipalId = LocalPeerIdentityProvider.BindPrincipal(peer, request.PrincipalId)
                };

                var result = await _handler(request, cancellationToken);
                response = new RpcResponse(request.Id, true, BrokerJson.ToElement(result ?? new { }), null);
            }
            catch (Exception ex)
            {
                var code = ex.GetType().GetProperty("Code")?.GetValue(ex)?.ToString() ?? "server_error";
                response = new RpcResponse(TryGetId(line), false, null, new RpcError(code, ex.Message));
            }

            await writer.WriteLineAsync(JsonSerializer.Serialize(response, BrokerJson.Options));
        }
    }

    private static string TryGetId(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() ?? "unknown" : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    private static void SetOwnerOnlyPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            TryDeleteSocket(path);
            throw new IOException($"Unable to restrict Unix socket permissions for '{path}'.");
        }
    }

    private static void TryDeleteSocket(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (FileNotFoundException)
        {
        }
        catch
        {
            // Binding will fail with the original reason if a stale socket cannot be removed.
        }
    }
}

public sealed class RpcCallException : Exception
{
    public RpcCallException(string code, string message) : base(message) => Code = code;
    public string Code { get; }
}
