using CredentialBroker.BrokerHost;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;
using CredentialBroker.Transport;

var home = BrokerPaths.ResolveHome();
Directory.CreateDirectory(home);
using var instanceLock = BrokerInstanceLock.Acquire(home);
var adminAuth = new AdminTokenAuthenticator(Environment.GetEnvironmentVariable("CB_ADMIN_TOKEN"));

var configPath = Environment.GetEnvironmentVariable("CB_RESOURCE_CONFIG");
if (string.IsNullOrWhiteSpace(configPath))
    configPath = Path.Combine(AppContext.BaseDirectory, "config", "resources.json");

Console.Error.WriteLine($"Credential Broker prototype");
Console.Error.WriteLine($"Home:   {home}");
Console.Error.WriteLine($"Config: {configPath}");
Console.Error.WriteLine("SECURITY PROFILE: personal-development prototype; not a production isolation boundary.");

var registry = new JsonResourceRegistry(configPath);
var policy = new DefaultPolicyEngine();
var keyProtector = PlatformKeyProtectorFactory.Create(home);
var vault = new EncryptedFileSecretStore(Path.Combine(home, "vault"), keyProtector);
var audit = new JsonlAuditSink(Path.Combine(home, "audit"));
var runner = new BasicProcessRunner();

var stateStore = new JsonBrokerStateStore(home);
var runtime = new BrokerRuntime(registry, policy, vault, runner, audit, stateStore: stateStore);
var clients = new ClientPairingStore(home);

var publicEndpoint = TransportEndpoints.Public(home);
var adminEndpoint = TransportEndpoints.Admin(home);
var hostInfo = new BrokerHostInfo(
    "0.3.0-preview",
    OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "unknown",
    "personal-development-prototype",
    keyProtector.Name,
    publicEndpoint,
    adminEndpoint);
var dispatcher = new RpcDispatcher(runtime, hostInfo, clients, adminAuth,
    new AdminSettings(configPath, Path.Combine(home, "audit", "audit.jsonl")));
var publicServer = new LocalRpcServer(publicEndpoint, dispatcher.HandlePublicAsync);
var adminServer = new LocalRpcServer(adminEndpoint, dispatcher.HandleAdminAsync);

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

var sweeper = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    try
    {
        while (await timer.WaitForNextTickAsync(shutdown.Token))
            await runtime.SweepExpiredAsync(shutdown.Token);
    }
    catch (OperationCanceledException)
    {
    }
});

Console.Error.WriteLine($"Key protector: {keyProtector.Name}");
Console.Error.WriteLine($"Public IPC: {publicEndpoint}");
Console.Error.WriteLine($"Admin IPC:  {adminEndpoint}");
Console.Error.WriteLine("Press Ctrl+C to stop.");

try
{
    await Task.WhenAll(
        publicServer.RunAsync(shutdown.Token),
        adminServer.RunAsync(shutdown.Token),
        sweeper);
}
catch (OperationCanceledException)
{
}
