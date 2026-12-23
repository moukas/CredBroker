using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.BrokerHost;
using CredentialBroker.Infrastructure;
using CredentialBroker.Transport;
using CredentialBroker.Core;

namespace CredentialBroker.SmokeTests;

internal static class BackupChecks
{
    internal static string? ExchangeDirectory;

    sealed class Verify : IIdentityVerifier
    {
        public bool Allowed;
        public Action? During;
        public Task<bool> VerifyAsync(IdentityChallenge challenge, CancellationToken ct)
        {
            During?.Invoke();
            return Task.FromResult(Allowed);
        }
    }

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    static void Check(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    static async Task Denied(Func<Task> call)
    {
        try { await call(); }
        catch (BrokerException) { return; }
        throw new InvalidOperationException("Backup operation unexpectedly succeeded.");
    }

    public static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("cb-backup-");
        try { await Exercise(root.FullName); }
        finally { root.Delete(true); }
    }

    static async Task Exercise(string home)
    {
        var clock = new Clock();
        var verifier = new Verify();
        var audit = new MemoryAuditSink();
        // The opt-in exchange directory only contains synthetic test vectors.
        var password = ExchangeDirectory==null ? Guid.NewGuid().ToString("N") + "ž" : "test-only-roundtrip-ž-42";
        EncryptedFileSecretStore Vault(string dir)
        {
            var protector = Environment.GetEnvironmentVariable("CB_KEY_PROTECTOR");
            var phrase = Environment.GetEnvironmentVariable("CB_VAULT_PASSPHRASE");
            try
            {
                Environment.SetEnvironmentVariable("CB_KEY_PROTECTOR",OperatingSystem.IsWindows() ? "dpapi" : "passphrase");
                Environment.SetEnvironmentVariable("CB_VAULT_PASSPHRASE",Guid.NewGuid().ToString());
                return new(Path.Combine(dir,"vault"),PlatformKeyProtectorFactory.Create(dir));
            }
            finally
            {
                Environment.SetEnvironmentVariable("CB_KEY_PROTECTOR",protector);
                Environment.SetEnvironmentVariable("CB_VAULT_PASSPHRASE",phrase);
            }
        }
        BrokerRuntime Runtime(EncryptedFileSecretStore store, IIdentityVerifier? auth) => new(
            new SingleResourceRegistry(new FakeRegistry().Find("local/demo/env-check")!),
            new DefaultPolicyEngine(), store, new CaptureProcessRunner(), audit, identityVerifier: auth);
        var source = Vault(home);
        var runtime = Runtime(source,verifier);
        var broker = new BackupService(home,runtime,source,audit,clock);
        Task<BackupResult> Call(BackupRequest request) => broker.Execute(request, default);
        async Task<BackupStatus> Status() => await broker.Status(default);
        int Files() => Directory.GetFiles(home,"*.cbbak").Length;
        var values = new Dictionary<string,string> { ["vault/plain"] = "fixture-secret\nžluťoučký 🦊" };
        foreach (var spec in CredentialCatalog.Kinds)
            values["vault/"+spec.Kind] = JsonSerializer.Serialize(TypedCredentialChecks.Fields(spec.Kind,true));
        foreach (var (reference, value) in values)
            await source.PutAsync(new(reference, "demo", null, clock.Now, null,
                reference == "vault/plain" ? "imported" : "credential:"+reference[6..]), value);
        await source.PutAsync(new("local/demo/run/value","demo","run",clock.Now,null,"generated"),"ephemeral");
        var directory = new BackupRequest("directory","initial",Directory:home);
        await Denied(()=>Call(directory));
        await Denied(()=>new BackupService(home,Runtime(source,null),source,audit).Execute(directory,default));
        verifier.Allowed = true;
        await Call(directory);
        var rev = (await Status()).Revision;
        var generate = new BackupRequest("generate",rev,Directory:home,Password:password);
        var key = await Call(generate);
        var other = await Call(generate);
        Check(!File.ReadAllText(key.Path!).Contains("AGE-SECRET-KEY-"),"Unprotected recovery key");
        var add = new BackupRequest("add",rev,KeyFile:key.Path,Password:password,Fingerprint:key.Digest);
        await Denied(()=>Call(add with { Fingerprint=other.Digest }));
        verifier.Allowed = false;
        await Denied(()=>Call(add with { Fingerprint=other.Digest,KeyFile=other.Path }));
        Check((await Status()).Recipients.Length==0,"Unauthorized enrollment");
        verifier.Allowed = true;
        await Call(add);
        var first = await Status();
        rev = first.Revision;
        var create = new BackupRequest("create",rev);
        var plan = new BackupRequest("schedule",rev,Interval:"daily");
        var once = new BackupRequest("password",rev,Password:password);
        var endpoint = new LocalTransportEndpoint(LocalTransportKind.NamedPipe,"test");
        var info = new BrokerHostInfo("test","test","test","test",endpoint,endpoint);
        var dispatcher = new RpcDispatcher(runtime,info,new ClientPairingStore(home),
            new AdminTokenAuthenticator(new string('t',64)), backups:broker);
        var request = new RpcRequest("test","admin.backup.execute","client",BrokerJson.ToElement(create),AdminToken:"bad");
        await Denied(()=>dispatcher.HandlePublicAsync(request,default));
        await Denied(()=>dispatcher.HandleAdminAsync(request,default));
        await Denied(()=>Call(create with { Fingerprint=other.Digest }));
        await Denied(()=>Call(create with { Password=password }));
        verifier.Allowed = false;
        await Denied(()=>Call(create));
        await Denied(()=>Call(plan));
        await Denied(()=>Call(once));
        await Denied(()=>Call(new("remove",rev,Fingerprint:first.Recipients.Single().Fingerprint)));
        await Denied(()=>Call(add with { Revision=rev,KeyFile=other.Path,Fingerprint=other.Digest }));
        verifier.Allowed = true;
        var policy = Path.Combine(home,"vault","backups.sealed");
        var saved = File.ReadAllBytes(policy);
        void Tamper() => File.WriteAllText(policy,JsonSerializer.Serialize(new { Directory=home, Keys=new[]{other.Digest} }));
        verifier.During = Tamper;
        await Denied(()=>Call(create));
        verifier.During = null;
        Check((await Status()).Revision=="invalid","Forged policy accepted");
        await Denied(()=>Call(create));
        File.WriteAllBytes(policy,saved);
        await Call(plan);
        await broker.Tick(default);
        Check(Files()==0,"Premature export");
        clock.Now=clock.Now.AddDays(1);
        Tamper();
        await broker.Tick(default);
        File.WriteAllBytes(policy,saved);
        await broker.Tick(default);
        Check(Files()==0 && (await Status()).Interval==null,"Scheduled export after tampering");
        await Call(plan);
        clock.Now=clock.Now.AddDays(1);
        await new BackupService(home,runtime,source,audit,clock).Tick(default);
        Check(Files()==0,"Schedule survived restart");
        await broker.Tick(default);
        await broker.Tick(default);
        Check(Files()==1,"Schedule did not run exactly once");
        var archive = (await Status()).LastFile!;
        var bytes = File.ReadAllBytes(archive);
        Check(!Encoding.UTF8.GetString(bytes).Contains("fixture-secret") && !Encoding.UTF8.GetString(bytes).Contains("vault/plain"),"Cleartext archive");
        await Denied(()=>Call(create));
        var single = await Call(once with { Revision=(await Status()).Revision });
        await Call(add with { Revision=(await Status()).Revision,KeyFile=other.Path,Fingerprint=other.Digest });
        var both = await Status();
        Check(both.Interval==null && both.Recipients.Length==2,"Changing recipients did not disarm plan");
        var multi = await Call(create with { Revision=both.Revision });
        foreach (var k in new[]{key,other})
            Check((await Call(new("preview",(await Status()).Revision,Archive:multi.Path,KeyFile:k.Path,Password:password))).Count==values.Count,"Multi-key decryption");
        await Call(new("remove",(await Status()).Revision,Fingerprint:first.Recipients.Single().Fingerprint));
        var rotated = await Call(create with { Revision=(await Status()).Revision });
        var after = await Status();
        await Denied(()=>Call(new("preview",after.Revision,KeyFile:key.Path,Password:password,Archive:rotated.Path)));
        verifier.Allowed=false;
        await Denied(()=>Call(new("delete",after.Revision,Archive:rotated.Path)));
        Check(File.Exists(rotated.Path),"Unauthorized deletion");
        verifier.Allowed=true;
        await Call(new("delete",after.Revision,Archive:rotated.Path));
        Check(!File.Exists(rotated.Path),"Authorized removal");
        var latest = File.ReadAllBytes(policy);
        File.WriteAllBytes(policy,saved);
        Check((await Status()).Revision=="invalid","An old list of authorized recipients was replayed");
        await Denied(()=>Call(create));
        File.WriteAllBytes(policy,latest);
        var destination = Path.Combine(home,"new");
        var store = Vault(destination);
        var restore = new BackupService(destination,Runtime(store,verifier),store,audit);
        Task<BackupResult> Import(BackupRequest r) => restore.Execute(r,default);
        var preview = new BackupRequest("preview","initial",KeyFile:key.Path,Password:password,Archive:archive);
        await Denied(()=>Import(preview with { KeyFile=other.Path }));
        await Denied(()=>Import(preview with { Password="wrong" }));
        var result = await Import(preview);
        Check(result.Count==values.Count && result.Profiles!.Contains("env-check") && result.Security!=null &&
            !JsonSerializer.Serialize(result).Contains("fixture-secret"),"Invalid preview");
        var commit = preview with { Action="restore", Digest=result.Digest, Selection="vault/plain" };
        verifier.Allowed=false;
        await Denied(()=>Import(commit));
        verifier.Allowed=true;
        await Denied(()=>Import(commit with { Archive=single.Path,KeyFile=null }));
        bytes[^1]^=1;
        File.WriteAllBytes(archive,bytes);
        await Denied(()=>Import(preview));
        Check(await store.GetMetadataAsync("vault/plain")==null,"Unauthorized import");
        bytes[^1]^=1;
        File.WriteAllBytes(archive,bytes);
        Check((await Import(commit)).Count==1,"Selective recovery");
        preview=preview with { Archive=single.Path, KeyFile=null, Revision=(await restore.Status(default)).Revision };
        result=await Import(preview);
        Check(result.Conflicts!.Single()=="vault/plain","Conflict missing");
        await Denied(()=>Import(preview with { Action="restore",Digest=result.Digest,Selection="vault/plain" }));
        await Import(preview with { Action="restore",Digest=result.Digest });
        foreach (var (reference, expected) in values)
        {
            var meta = await store.GetMetadataAsync(reference);
            Check(meta!.Disabled && meta.OwnerProject=="demo","Restored access was enabled");
            await Denied(()=>store.ResolveAsync(reference));
            await store.UpdateMetadataAsync(meta with { Disabled=false },default);
            Check(await store.ResolveAsync(reference)==expected,"Incorrect recovered value "+reference);
        }
        if (ExchangeDirectory is {} exchange)
        {
            string Digest(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)));
            var id = OperatingSystem.IsWindows() ? "win" : "unix";
            var mine = Path.Combine(exchange,id);
            var theirs = Path.Combine(exchange,id=="win"?"unix":"win");
            Directory.CreateDirectory(exchange);
            File.Copy(archive,mine+".cbbak",true);
            File.Copy(key.Path!,mine+".age",true);
            File.WriteAllText(mine+".json",JsonSerializer.Serialize(values.ToDictionary(k=>k.Key,v=>Digest(v.Value))));
            if (File.Exists(theirs+".json"))
            {
                var thirdHome=Path.Combine(home,"portable");
                var third=Vault(thirdHome);
                var otherBroker=new BackupService(thirdHome,Runtime(third,verifier),third,audit);
                var cross=new BackupRequest("preview","initial",KeyFile:theirs+".age",Archive:theirs+".cbbak",Password:password);
                var inspected=await otherBroker.Execute(cross,default);
                var restored=await otherBroker.Execute(cross with { Action="restore",Digest=inspected.Digest },default);
                var hashes=JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(theirs+".json"))!;
                Check(restored.Count==values.Count && hashes.Count==values.Count,"Cross-platform record count");
                foreach (var (reference,hash) in hashes)
                {
                    var m=await third.GetMetadataAsync(reference);
                    await third.UpdateMetadataAsync(m! with { Disabled=false },default);
                    Check(Digest((await third.ResolveAsync(reference))!)==hash,"Cross-platform mismatch "+reference);
                }
                Console.WriteLine($"PASS  Cross-platform restore into {id}, {restored.Count} exact matches");
            }
        }
        Check(!JsonSerializer.Serialize(audit.Events).Contains(password),"Password logged");
    }
}
