using CredentialBroker.Transport;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace CredentialBroker.SmokeTests;

internal static class TransportSecurityChecks
{
    internal static async Task Run()
    {
        var dir = Directory.CreateTempSubdirectory("cb-tls-");
        try
        {
            foreach (bool admin in new[] { false, true })
            {
                string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                var pin = Path.Combine(dir.FullName, "pin");
                var endpoint = OperatingSystem.IsWindows()
                    ? new LocalTransportEndpoint(LocalTransportKind.NamedPipe, "cb-tls-" + Guid.NewGuid().ToString("N"))
                    : new LocalTransportEndpoint(LocalTransportKind.UnixDomainSocket, Path.Combine(dir.FullName, "test.sock"));
                endpoint = endpoint with { PinPath = pin, IsAdmin = admin };
                int received = 0;
                var server = new LocalRpcServer(endpoint, (_,_) => Task.FromResult<object?>(Interlocked.Increment(ref received)), admin ? secret : null);
                using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var worker = server.RunAsync(lifetime.Token);
                try
                {
                    var client = new LocalRpcClient(endpoint,"test",adminToken:admin ? secret : null);
                    if (await client.CallAsync<int>("health") != 1) throw new Exception("TLS roundtrip failed.");
                    var correct = File.ReadAllBytes(pin);
                    if (correct.Length != (admin ? 64 : 32)) throw new Exception("Unexpected pin format.");
                    async Task Refuse(LocalRpcClient invalid)
                    {
                        try { await invalid.CallAsync<int>("must-not-dispatch"); }
                        catch (AuthenticationException) { return; }
                        throw new Exception("Invalid endpoint identity accepted.");
                    }
                    if (admin) await Refuse(new LocalRpcClient(endpoint,"test",adminToken:Guid.NewGuid().ToString()));
                    File.WriteAllBytes(pin, RandomNumberGenerator.GetBytes(correct.Length));
                    await Refuse(client);
                    File.WriteAllBytes(pin, []);
                    await Refuse(client);
                    if (received != 1) throw new Exception("Untrusted channel reached the dispatcher.");
                    File.WriteAllBytes(pin, correct);
                    await Task.WhenAll(Enumerable.Range(0,12).Select(_ => client.CallAsync<int>("health")));
                    if (received != 13) throw new Exception("Concurrent TLS requests lost.");
                }
                finally
                {
                    lifetime.Cancel();
                    try { await worker; } catch (OperationCanceledException) { }
                }
            }
        }
        finally { dir.Delete(true); }
    }
}
