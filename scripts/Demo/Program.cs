using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Transport;

if (!OperatingSystem.IsWindows() || args is not ([] or ["--check"]))
{
    Console.Error.WriteLine("Usage on Windows: run-demo.cmd [--check]");
    return 2;
}

var check = args.Length == 1;
var home = Directory.CreateTempSubdirectory("cb-demo-");
var registry = Path.Combine(home.FullName, "resources.json");
var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
Environment.SetEnvironmentVariable("CB_PIPE_INSTANCE", Guid.NewGuid().ToString("N"));
using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(10));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
var children = new List<Process>();
try
{
    var profile = new ResourceDefinition
    {
        Id = "demo/sandbox/check", DisplayName = "Demo – kontrola předání klíče API",
        CredentialKind = "ApiKey", Environment = BrokerEnvironment.Sandbox,
        AllowedOperations = ["process.run"], AllowedDeliveries = [DeliveryMode.ProcessEnv],
        ProcessProfile = new ProcessProfileDefinition
        {
            CredentialReference = "demo/sandbox/key",
            Platforms = new Dictionary<string, ProcessLaunchDefinition>
            {
                ["windows"] = new()
                {
                    Executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    FixedArguments = ["/d", "/c", "if defined API_KEY (echo OK) else (exit /b 1)"]
                }
            }
        }
    };
    File.WriteAllText(registry, JsonSerializer.Serialize(new[] { profile }, BrokerJson.Options));
    var broker = Start("BrokerHost");
    var admin = new LocalRpcClient(TransportEndpoints.Admin(home.FullName), "demo-admin", adminToken: token);
    var pair = await admin.CallAsync<PairClientOutput>("admin.client.pair", new PairClientInput("demo-client"), cancel.Token);
    await admin.CallAsync<SimpleStatusOutput>("admin.credential.put", new CredentialPutInput(
        profile.ProcessProfile.CredentialReference, "ApiKey",
        new() { ["apiKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) }, "demo", 600), cancel.Token);
    var client = new LocalRpcClient(TransportEndpoints.Public(home.FullName), pair.ClientId, pair.ClientToken);
    var session = await client.CallAsync<OpenSessionOutput>("session.open", new OpenSessionInput("demo", 600), cancel.Token);
    var input = new AccessRequestInput(session.SessionId, profile.Id, ["process.run"], 300,
        DeliveryMode.ProcessEnv, "Ověření přítomnosti testovacího klíče bez výpisu jeho hodnoty.", "demo-check");
    var request = await client.CallAsync<AccessRequestOutput>("access.request", input, cancel.Token);
    if (request.State != AccessRequestState.Pending) throw new InvalidOperationException("Expected manual approval.");

    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    var url = $"http://127.0.0.1:{port}/";
    var ui = Start("ApprovalUi", port);
    using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
    using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
    startup.CancelAfter(TimeSpan.FromSeconds(20));
    while (true)
    {
        if (broker.HasExited || ui.HasExited) throw new InvalidOperationException("Demo startup failed.");
        try
        {
            var pending = await http.GetFromJsonAsync<PendingRequestView[]>(url + "api/pending", BrokerJson.Options, startup.Token);
            if (pending?.SingleOrDefault()?.RequestId == request.RequestId) break;
        }
        catch (HttpRequestException) { }
        await Task.Delay(200, startup.Token);
    }
    Console.WriteLine($"Demo: {url}");
    if (check)
        await admin.CallAsync<GrantRecord>("admin.request.approve", new ApproveRequestInput(request.RequestId), cancel.Token);
    else
    {
        Console.WriteLine("V prohlížeči povolte nebo zamítněte testovací žádost. Demo ukončíte Ctrl+C.");
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { Console.WriteLine("Otevřete uvedenou adresu ručně."); }
    }
    while (request.State == AccessRequestState.Pending)
    {
        await Task.Delay(500, cancel.Token);
        request = await client.CallAsync<AccessRequestOutput>("access.request", input, cancel.Token);
    }
    if (request.GrantId is { } grant)
    {
        var run = await client.CallAsync<ProcessRunOutput>("process.run", new ProcessRunInput(grant), cancel.Token);
        ExecutionRecordView result;
        do
        {
            await Task.Delay(150, cancel.Token);
            result = await client.CallAsync<ExecutionRecordView>("execution.status", new ExecutionStatusInput(run.ExecutionId), cancel.Token);
        } while (result.State is ExecutionState.Starting or ExecutionState.Running);
        if (result.State != ExecutionState.Completed || result.Stdout.Trim() != "OK")
            throw new InvalidOperationException("API_KEY check failed.");
        Console.WriteLine("OK - proces obdržel testovací klíč API.");
    }
    else if (check) throw new InvalidOperationException("Missing demo grant.");
    else Console.WriteLine($"Stav žádosti: {request.State}. Proces nebyl spuštěn.");
    if (!check)
    {
        Console.WriteLine("Stisknutím Enter ukončíte demo a odstraníte dočasný trezor.");
        await Console.In.ReadLineAsync().WaitAsync(cancel.Token);
    }
    return 0;
}
catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return check ? 1 : 0; }
catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
finally
{
    foreach (var child in children.AsEnumerable().Reverse())
    {
        if (!child.HasExited) child.Kill(entireProcessTree: true);
        child.WaitForExit();
        child.Dispose();
    }
    home.Delete(recursive: true);
}

Process Start(string component, int? port = null)
{
    var project = "CredentialBroker." + component;
    var start = new ProcessStartInfo(Path.GetFullPath($"src/{project}/bin/Release/net10.0/{project}.exe"))
    {
        UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = home.FullName
    };
    foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("CB_", StringComparison.OrdinalIgnoreCase)).ToArray())
        start.Environment.Remove(name);
    start.Environment["CB_PIPE_INSTANCE"] = Environment.GetEnvironmentVariable("CB_PIPE_INSTANCE");
    start.Environment["CB_HOME"] = home.FullName;
    start.Environment["CB_RESOURCE_CONFIG"] = registry;
    start.Environment["CB_KEY_PROTECTOR"] = "dpapi";
    start.Environment["CB_ADMIN_TOKEN"] = token;
    if (port.HasValue) start.Environment["CB_UI_PORT"] = port.ToString();
    var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch " + component);
    children.Add(process);
    return process;
}
