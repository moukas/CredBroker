using CredentialBroker.Contracts;
using CredentialBroker.Core;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace CredentialBroker.SmokeTests;

internal static class AgentChecks
{
    private sealed class Verify : IIdentityVerifier
    {
        public int Count;
        public Task<bool> VerifyAsync(IdentityChallenge challenge, CancellationToken ct)
        {
            Count++;
            return Task.FromResult(challenge.Operations is ["ssh.agent"] &&
                challenge.Workload!.Contains("SHARED AGENT") && challenge.TtlSeconds <= 300);
        }
    }

    private static async Task<Stream> Connect(string endpoint, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".",Path.GetFileName(endpoint),PipeDirection.InOut,PipeOptions.Asynchronous);
            await pipe.ConnectAsync(2000,ct);
            return pipe;
        }
        var socket = new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint),ct);
        return new NetworkStream(socket,true);
    }

    static async Task Probe(string endpoint)
    {
        using var limit = new CancellationTokenSource(5000);
        using var stream = await Connect(endpoint,limit.Token);
        foreach (byte op in new byte[]{11,13,17,18,19,23,27,11})
        {
            await stream.WriteAsync(new byte[]{0,0,0,1,op},limit.Token);
            var length = new byte[4];
            await stream.ReadExactlyAsync(length,limit.Token);
            var size = BinaryPrimitives.ReadInt32BigEndian(length);
            if (size is <1 or >65536) throw new Exception("Frame size");
            var answer = new byte[size];
            await stream.ReadExactlyAsync(answer,limit.Token);
            if (op == 11 ? answer[0]!=12 || BinaryPrimitives.ReadInt32BigEndian(answer.AsSpan(1))!=1 : answer[0]!=5)
                throw new Exception("Unexpected agent response");
        }
    }

    public static async Task Run()
    {
        using var key = RSA.Create(2048);
        await Exercise(key.ExportRSAPrivateKeyPem(),"SHA256:"+new string('A',43),"demo",null);
    }

    public static async Task Exercise(string key, string fingerprint, string user, Func<string,Task>? clients, int port = 22, int minimumSignatures = 3)
    {
        var resource = new ResourceDefinition {
            Id="demo/ssh", DisplayName="Agent", Environment=BrokerEnvironment.Dev, AllowedClients=["client"],
            CredentialKind="SshPrivateKey", Ssh=new("demo/key",user,fingerprint,null),
            AllowedOperations=["ssh.agent"],AllowedDeliveries=[DeliveryMode.SshBroker],
            ApprovalMode=ApprovalMode.Auto, Endpoint=$"ssh://127.0.0.1:{port}" };
        var clock = new MutableTimeProvider { Current = DateTimeOffset.UtcNow };
        var verifier = new Verify();
        var audit = new MemoryAuditSink();
        var runtime = new BrokerRuntime(new SingleResourceRegistry(resource),new DefaultPolicyEngine(),new MemorySecretStore(),
            new CaptureProcessRunner(),audit,clock,identityVerifier:verifier);
        try
        {
            await runtime.PutCredentialAsync(new("demo/key","SshPrivateKey",new(){["privateKey"]=key},"demo"));
            var session = await runtime.OpenSessionAsync("client",new("demo"));
            var req = await runtime.RequestAccessAsync("client",new(session.SessionId,resource.Id,resource.AllowedOperations,900,
                DeliveryMode.SshBroker,Environment:BrokerEnvironment.Dev));
            if (req.State!=AccessRequestState.Pending) throw new Exception("Missing approval");
            var grant = await runtime.ApproveAsync(new(req.RequestId));
            if (verifier.Count!=1) throw new Exception("Expected identity check");
            try { await runtime.ExecuteSshAsync("client",new(grant.Id)); throw new Exception("Command substitution"); }
            catch (BrokerException e) when (e.Code=="delivery_mismatch") { }
            var lease = await runtime.StartAgentAsync("client",new(grant.Id));
            try { await runtime.StartAgentAsync("client",new(grant.Id)); throw new Exception("Grant reused"); }
            catch (BrokerException e) when (e.Code=="grant_consumed") { }
            await Task.WhenAll(Probe(lease.Socket),Probe(lease.Socket));
            if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(Environment.SystemDirectory,"OpenSSH","ssh-add.exe")))
            {
                var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"OpenSSH","ssh-add.exe"), "-L")
                    { UseShellExecute=false, RedirectStandardOutput=true, RedirectStandardError=true, CreateNoWindow=true };
                info.Environment["SSH_AUTH_SOCK"] = lease.Socket;
                using var process = System.Diagnostics.Process.Start(info)!;
                var text = await process.StandardOutput.ReadToEndAsync();
                await process.WaitForExitAsync();
                if (process.ExitCode!=0 || !text.Contains("CredBroker")) throw new Exception("Windows OpenSSH agent discovery failed");
            }
            if (clients != null)
            {
                await clients(lease.Socket);
                if (audit.Events.Count(e=>e.EventType=="ssh.agent" && e.Decision=="signed")<minimumSignatures)
                    throw new Exception("Missing signature audit events");
            }
            await runtime.ReleaseGrantAsync("client",new(grant.Id));
            bool Closed(string id)
            {
                lock (audit.Events) return audit.Events.Any(e=>e.EventType=="ssh.agent" && e.Decision=="closed" && e.GrantId==id);
            }
            for (int i=0;i<100 && !Closed(grant.Id);i++)
                await Task.Delay(20);
            if (!Closed(grant.Id) ||
                !OperatingSystem.IsWindows() && File.Exists(lease.Socket)) throw new Exception("Agent remained after revocation");
            var repeat = await runtime.RequestAccessAsync("client",new(session.SessionId,resource.Id,resource.AllowedOperations,
                15, DeliveryMode.SshBroker, Environment:BrokerEnvironment.Dev));
            var shortGrant = await runtime.ApproveAsync(new(repeat.RequestId));
            var shortLease = await runtime.StartAgentAsync("client",new(shortGrant.Id));
            clock.Current = shortLease.ExpiresAt.AddSeconds(1);
            await runtime.SweepExpiredAsync();
            for (int i=0;i<100 && !Closed(shortGrant.Id);i++) await Task.Delay(20);
            if (!Closed(shortGrant.Id)) throw new Exception("Agent remained after expiry");
        }
        finally { await runtime.StopAgentsAsync(); }
    }
}
