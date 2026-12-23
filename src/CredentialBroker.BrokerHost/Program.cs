using CredentialBroker.BrokerHost;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;
using CredentialBroker.Transport;

if (args is ["--check-identity"])
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
    {
        Console.WriteLine("This diagnostic requires Windows 11.");
        Environment.ExitCode = 2;
        return;
    }
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        var available = await WindowsHello.IsAvailableAsync(timeout.Token);
        Console.WriteLine($"Windows Hello available: {available}");
        Environment.ExitCode = available ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Windows Hello: {ex.GetType().Name} (0x{ex.HResult:X8})");
        Environment.ExitCode = 2;
    }
    return;
}

var home = BrokerPaths.ResolveHome();
CredentialBroker.Contracts.UiLanguage.Initialize(home);
Directory.CreateDirectory(home);
using var instanceLock = BrokerInstanceLock.Acquire(home);
var supervised = Environment.GetEnvironmentVariable("CB_ADMIN_STDIN") == "1";
var adminToken = LocalLaunch.AdminToken();
var adminAuth = new AdminTokenAuthenticator(adminToken);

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
var security = new SecurityFile(home);
var runtime = new BrokerRuntime(registry, policy, vault, runner, audit, stateStore: stateStore,
    identityVerifier: new SystemIdentityVerifier(), security: security.Load(), externalSources: ExternalSources.Load(home));
using var queueSignal = OperatingSystem.IsWindows() &&
    Guid.TryParseExact(Environment.GetEnvironmentVariable("CB_QUEUE_SIGNAL"), "N", out var signalId) &&
    EventWaitHandle.TryOpenExisting($"CredBroker-{signalId:N}", out var signal) ? signal : null;
if (queueSignal != null)
    runtime.PendingChanged += () => { try { queueSignal.Set(); } catch (ObjectDisposedException) { } };
var clients = new ClientPairingStore(home);

var publicEndpoint = TransportEndpoints.Public(home);
var adminEndpoint = TransportEndpoints.Admin(home);
var hostInfo = new BrokerHostInfo(
    "0.3.0-rc.2",
    OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "unknown",
    "personal-development-prototype",
    keyProtector.Name,
    publicEndpoint,
    adminEndpoint);
var backups = new BackupService(home, runtime, vault, audit);
var dispatcher = new RpcDispatcher(runtime, hostInfo, clients, adminAuth,
    new AdminSettings(configPath, Path.Combine(home, "audit", "audit.jsonl")), security.Save, backups);
var publicServer = new LocalRpcServer(publicEndpoint, dispatcher.HandlePublicAsync);
var adminServer = new LocalRpcServer(adminEndpoint, dispatcher.HandleAdminAsync, adminToken);

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

// Only the tray owns this inherited input. Its exit also ends a supervised broker.
if (supervised) _ = Task.Run(() => { Console.ReadLine(); shutdown.Cancel(); });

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
    var listeners = new[] { publicServer.RunAsync(shutdown.Token), adminServer.RunAsync(shutdown.Token) };
    var services = new[] { ApprovalWebhook.RunAsync(runtime, shutdown.Token),
        UnixNotifications.RunAsync(runtime, shutdown.Token), backups.Run(shutdown.Token), runtime.RunRevocationsAsync(shutdown.Token), sweeper };
    await Task.WhenAny(listeners);
    shutdown.Cancel();
    await Task.WhenAll(listeners.Concat(services));
}
catch (OperationCanceledException)
{
}
finally { await runtime.StopAgentsAsync(); }
