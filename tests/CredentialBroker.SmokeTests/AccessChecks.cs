using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.SmokeTests;

internal static class AccessChecks
{
    const string Principal = "peer|client:agent|scope:one";
    const string Id = "local/demo/env-check";
    static ResourceDefinition Demo => new FakeRegistry().Find(Id)!;

    public static void Register(List<(string Name, Func<Task> Run)> tests)
    {
        tests.AddRange([
            ("Policy matrix enforces environment, profile and approval ceilings", Policy),
            ("32 concurrent retries share one process and one child grant", Retry),
            ("Approval can narrow consent to exactly one execution", Narrow),
            ("Denied requests cannot be approved or replayed as grants", Denial),
            ("Consent cannot be substituted for an execution grant", Shape),
            ("Generated references cannot cross sessions in the same project", SessionIsolation),
            ("Expired credential removes waiting approvals", PendingExpiry),
            ("Pending credentials expiring during downtime stay expired after restart", OfflineExpiry),
            ("Concurrent approval and denial yield one final decision", DecisionRace),
            ("PowerShell registration requires pinned scripts and fixed inputs", ScriptPolicy),
            ("Registry separates environments and rejects ambiguous profiles", Registry),
            ("Profile, session and credential deadlines cap approved access", Limits),
            ("Two real workloads receive isolated environments without broker tokens", EnvironmentIsolation),
            ("Large simultaneous stdout and stderr drain within the output limit", OutputLimit),
            ("Related credential values are redacted in either order", Redaction)
        ]);
        foreach (var reason in new[] { "revoke", "close", "unpair", "expire", "replace" })
            tests.Add(($"Running consent work stops on {reason}", () => Stop(reason)));
    }

    static void Check(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }

    static async Task Reject(string code, Func<Task> action)
    {
        try { await action(); }
        catch (BrokerException e) when (e.Code == code) { return; }
        throw new InvalidOperationException($"Expected {code}.");
    }

    sealed class HoldRunner : IProcessRunner
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Count;
        public async Task<ProcessResult> RunAsync(string id, ProcessSpec spec, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            Started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            finally { Stopped.TrySetResult(); }
            throw new InvalidOperationException("Expected cancellation.");
        }
        public Task StopAsync(string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    sealed class Fixture
    {
        public readonly MutableTimeProvider Clock = new();
        public readonly HoldRunner Runner = new();
        public readonly BrokerRuntime Broker;
        public Fixture(ResourceDefinition? resource = null) =>
            Broker = new(new SingleResourceRegistry(resource ?? Demo), new DefaultPolicyEngine(),
                new MemorySecretStore(), Runner, new MemoryAuditSink(), Clock);
        public async Task<AccessRequestOutput> Request(int seconds = 600)
        {
            var session = await Broker.OpenSessionAsync(Principal, new("demo", seconds), verifiedConversationId: "one");
            return await Broker.RequestAccessAsync(Principal, new(session.SessionId, Id, ["process.run"],
                600, DeliveryMode.ProcessEnv, Reusable: true));
        }
        public async Task<GrantRecord> Approve(bool reusable = true) =>
            await Broker.ApproveAsync(new((await Request()).RequestId, Reusable: reusable));
        public Task<ProcessRunOutput> Run(GrantRecord grant, string key = "run") =>
            Broker.RunProcessAsync(Principal, new("", ConsentId: grant.Id, ExecutionKey: key));
    }

    static Task Policy()
    {
        var policy = new DefaultPolicyEngine();
        foreach (var (env, ceiling, manual) in new[] {
            (BrokerEnvironment.LocalTest, 28800, false), (BrokerEnvironment.Dev, 14400, false),
            (BrokerEnvironment.Sandbox, 900, true), (BrokerEnvironment.Staging, 3600, true),
            (BrokerEnvironment.Prod, 1800, true) })
        {
            var resource = Demo with { Environment = env };
            var input = new AccessRequestInput("session", Id, ["process.run"], int.MaxValue, DeliveryMode.ProcessEnv);
            var decision = policy.Evaluate(resource, input);
            Check(decision.Allowed && decision.RequiresApproval == manual && decision.EffectiveTtlSeconds == ceiling, env.ToString());
            Check(policy.ClampApprovalTtl(resource, ceiling, 11) == 11, "Approver cannot shorten access.");
            Check(policy.ClampApprovalTtl(resource, 12, 1000) == 12, "Approval expanded the request.");
            Check(policy.Evaluate(resource with { MaxTtlSeconds = 13 }, input).EffectiveTtlSeconds == 13, "Profile cap ignored.");
            Check(!policy.Evaluate(resource, input with { Operations = ["process.run", "write"] }).Allowed, "Mixed permissions accepted.");
            Check(!policy.Evaluate(resource, input with { Delivery = DeliveryMode.TemporaryFile }).Allowed, "Unexpected delivery.");
        }
        return Task.CompletedTask;
    }

    static async Task Retry()
    {
        var f = new Fixture();
        var grant = await f.Approve();
        var runs = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => f.Run(grant))));
        await f.Runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(runs.Select(x => x.ExecutionId).Distinct().Count() == 1 && f.Runner.Count == 1, "Duplicate execution.");
        var child = f.Broker.Inventory().Grants.Single(g => g.ParentConsentId == grant.Id);
        await Reject("grant_consumed", () => f.Broker.RunProcessAsync(Principal, new(child.Id)));
        await Reject("idempotency_conflict", () => f.Broker.RunProcessAsync(Principal,
            new("", ["changed"], ConsentId: grant.Id, ExecutionKey: "run")));
        await f.Broker.ReleaseGrantAsync(Principal, new(grant.Id));
    }

    static async Task Stop(string reason)
    {
        var f = new Fixture();
        var grant = await f.Approve();
        await f.Run(grant);
        await f.Runner.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        switch (reason)
        {
            case "revoke": await f.Broker.RevokeGrantAdminAsync(new(grant.Id)); break;
            case "close": await f.Broker.CloseSessionAsync(Principal, new(grant.SessionId)); break;
            case "unpair": await f.Broker.RevokeClientAsync("peer|client:agent"); break;
            case "expire": f.Clock.Current = grant.ExpiresAt; await f.Broker.SweepExpiredAsync(); break;
            case "replace": await f.Broker.ReplaceRegistryAsync(new SingleResourceRegistry(
                Demo with { Environment = BrokerEnvironment.Prod }), () => {}, default); break;
        }
        await f.Runner.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(f.Broker.Inventory().Grants.Length == 0, "A parent or child grant survived.");
        await Reject("grant_inactive", () => f.Run(grant, "next"));
    }

    static async Task Narrow()
    {
        var f = new Fixture();
        var grant = await f.Approve(false);
        Check(!grant.IsConsent, "Requested reuse overrode the approver.");
        await f.Broker.RunProcessAsync(Principal, new(grant.Id));
        await Reject("grant_consumed", () => f.Broker.RunProcessAsync(Principal, new(grant.Id)));
        await f.Broker.ReleaseGrantAsync(Principal, new(grant.Id));
    }

    static async Task Denial()
    {
        var f = new Fixture();
        var request = await f.Request();
        await f.Broker.DenyAsync(new(request.RequestId));
        await Reject("invalid_state", () => f.Broker.ApproveAsync(new(request.RequestId)));
        Check(f.Broker.Inventory().Grants.Length == 0 && f.Broker.ListPendingRequests().Count == 0, "Denied request stayed active.");
    }

    static async Task Shape()
    {
        var f = new Fixture();
        var grant = await f.Approve();
        await Reject("invalid_grant", () => f.Broker.RunProcessAsync(Principal, new(grant.Id)));
        await Reject("invalid_input", () => f.Run(grant, ""));
        await Reject("conversation_mismatch", () => f.Broker.OpenSessionAsync(Principal, new("demo", ConversationId: "two"), verifiedConversationId: "one"));
        Check(f.Broker.Inventory().Executions.Length == 0, "Invalid run allocated an execution.");
    }

    static async Task SessionIsolation()
    {
        var f = new Fixture();
        var first = await f.Broker.OpenSessionAsync(Principal, new("demo"));
        var secret = await f.Broker.GenerateSecretAsync(Principal, new(first.SessionId, "sample", "test"));
        var grant = await f.Approve(false);
        var run = await f.Broker.RunProcessAsync(Principal, new(grant.Id, SecretBindings:
            new Dictionary<string, string> { ["DEMO_SECRET"] = secret.SecretReference }));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        ExecutionRecordView state;
        do
        {
            await Task.Delay(10, limit.Token);
            state = f.Broker.GetExecutionStatus(Principal, new(run.ExecutionId));
        } while (state.State is ExecutionState.Starting or ExecutionState.Running);
        Check(state.State == ExecutionState.Failed && f.Runner.Count == 0, "A foreign reference reached the process.");
    }

    static ResourceDefinition StaticProfile => Demo with { ProcessProfile = Demo.ProcessProfile! with {
        AllowedDynamicEnvironmentVariables = [], StaticSecretBindings = new Dictionary<string, string> { ["API_TOKEN"] = "demo/key" } } };

    static async Task PendingExpiry()
    {
        var f = new Fixture(StaticProfile);
        await f.Broker.PutSecretAsync(new("demo/key", "fixture", "demo", 60));
        var request = await f.Request();
        f.Clock.Current = f.Clock.Current.AddSeconds(60);
        await f.Broker.SweepExpiredAsync();
        Check(f.Broker.ListPendingRequests().Count == 0, "Expired credential still presented for approval.");
        Check(f.Broker.GetAccessStatus(Principal, new(request.RequestId)) is AccessRequestRecord { State: AccessRequestState.Expired }, "Expected expiry.");
    }

    static async Task Limits()
    {
        foreach (var (session, profile, secret) in new[] { (60, 120, 180), (120, 60, 180), (120, 180, 60) })
        {
            var f = new Fixture(StaticProfile with { MaxTtlSeconds = profile });
            await f.Broker.PutSecretAsync(new("demo/key", "fixture", "demo", secret));
            var grant = await f.Broker.ApproveAsync(new((await f.Request(session)).RequestId, 900, Reusable: true));
            Check(grant.ExpiresAt == f.Clock.Current.AddSeconds(60), "Grant exceeded the earliest deadline.");
        }
    }

    static async Task OfflineExpiry()
    {
        var home = Directory.CreateTempSubdirectory("cb-expiry-");
        try
        {
            var clock = new MutableTimeProvider();
            var secrets = new MemorySecretStore();
            BrokerRuntime Open() => new(new SingleResourceRegistry(StaticProfile with { ApprovalMode = ApprovalMode.Manual }),
                new DefaultPolicyEngine(), secrets, new CaptureProcessRunner(), new MemoryAuditSink(), clock,
                stateStore: new JsonBrokerStateStore(home.FullName));
            var first = Open();
            await first.PutSecretAsync(new("demo/key", "fixture", "demo", 60));
            var session = await first.OpenSessionAsync("agent", new("demo"));
            var pending = await first.RequestAccessAsync("agent", new(session.SessionId, Id, ["process.run"], 3600, DeliveryMode.ProcessEnv));
            Check(first.ListPendingRequests().Count == 1, "Missing initial request.");
            clock.Current = clock.Current.AddSeconds(61);
            var second = Open();
            Check(second.GetAccessStatus("agent", new(pending.RequestId)) is AccessRequestRecord { State: AccessRequestState.Expired },
                "Restored a stale request.");
            await Reject("invalid_state", () => second.ApproveAsync(new(pending.RequestId)));
        }
        finally { home.Delete(true); }
    }

    static async Task DecisionRace()
    {
        var f = new Fixture();
        var request = await f.Request();
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Decide(bool allow)
        {
            await barrier.Task;
            try
            {
                if (allow) await f.Broker.ApproveAsync(new(request.RequestId, Reusable: true));
                else await f.Broker.DenyAsync(new(request.RequestId));
                return true;
            }
            catch (BrokerException e) when (e.Code == "invalid_state") { return false; }
        }
        var attempts = Enumerable.Range(0, 20).Select(i => Decide(i % 2 == 0)).ToArray();
        barrier.SetResult();
        var outcomes = await Task.WhenAll(attempts);
        Check(outcomes.Count(x => x) == 1, "More than one decision committed.");
        var final = (AccessRequestRecord)f.Broker.GetAccessStatus(Principal, new(request.RequestId));
        Check(final.State is AccessRequestState.Approved or AccessRequestState.Denied &&
            f.Broker.Inventory().Grants.Length == (final.State == AccessRequestState.Approved ? 1 : 0), "Decision and grant disagree.");
    }

    static Task ScriptPolicy()
    {
        var profile = new ProcessProfileDefinition
        {
            ScriptMode = "Token",
            StaticSecretBindings = new Dictionary<string, string> { ["CB_SCRIPT_TOKEN"] = "demo/key" }
        };
        var launch = new ProcessLaunchDefinition
        {
            Executable = "/usr/bin/pwsh", ScriptSha256 = new string('A', 64),
            FixedArguments = ["-NoProfile", "-NonInteractive", "-File", "/approved/test.ps1"]
        };
        Check(TrustedScript.Validate(profile, launch) == "/approved/test.ps1", "Valid script refused.");
        void Invalid(ProcessProfileDefinition p, ProcessLaunchDefinition l)
        {
            try { TrustedScript.Validate(p, l); }
            catch (BrokerException e) when (e.Code == "invalid_script") { return; }
            throw new InvalidOperationException("Invalid script profile was accepted.");
        }
        Invalid(profile with { AllowAdditionalArguments = true }, launch);
        Invalid(profile with { AllowedDynamicEnvironmentVariables = ["DYNAMIC"] }, launch);
        Invalid(profile with { ScriptMode = "Credential" }, launch);
        Invalid(profile, launch with { Executable = "pwsh" });
        Invalid(profile, launch with { ScriptSha256 = null });
        Invalid(profile, launch with { FixedArguments = ["-NoProfile", "-NonInteractive", "-Command", "Get-Date"] });
        return Task.CompletedTask;
    }

    static Task Registry()
    {
        var path = Path.GetTempFileName();
        try
        {
            JsonResourceRegistry Load(params ResourceDefinition[] items)
            {
                File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(items, BrokerJson.Options));
                return new JsonResourceRegistry(path);
            }
            var read = Demo with { ServerId = "demo", ProfileId = "read", Environment = BrokerEnvironment.Sandbox };
            var prod = read with { Id = "demo/prod/read", Environment = BrokerEnvironment.Prod };
            Check(Load(read, prod).List().Count == 2, "Same profile name across environments rejected.");
            foreach (var invalid in new[] {
                prod with { Environment = read.Environment }, prod with { MaxTtlSeconds = 0 },
                prod with { Endpoint = "https://example.invalid/?unwanted=query" },
                prod with { ProcessProfile = null },
                prod with { ProcessProfile = Demo.ProcessProfile! with { AllowedDynamicEnvironmentVariables = ["CB_SCRIPT_TOKEN"] } }
            })
            {
                try { Load(read, invalid); }
                catch (InvalidOperationException) { continue; }
                throw new InvalidOperationException("Invalid registry accepted.");
            }
        }
        finally { File.Delete(path); }
        return Task.CompletedTask;
    }

    static Task<ProcessResult> Child(string command, string value) =>
        new BasicProcessRunner().RunAsync(Guid.NewGuid().ToString("N"), new(
            OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh", null,
            OperatingSystem.IsWindows() ? ["-NoProfile", "-NonInteractive", "-Command", command] : ["-c", command],
            new Dictionary<string, string> { ["CB_TEST_VALUE"] = value }));

    static async Task EnvironmentIsolation()
    {
        var previous = Environment.GetEnvironmentVariable("CB_ADMIN_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("CB_ADMIN_TOKEN", "synthetic-parent");
            var command = OperatingSystem.IsWindows()
                ? "if ($env:CB_ADMIN_TOKEN) {exit 4}; Write-Output $env:CB_TEST_VALUE"
                : "test -z \"$CB_ADMIN_TOKEN\" || exit 4; echo \"$CB_TEST_VALUE\"";
            var results = await Task.WhenAll(Child(command, "alpha"), Child(command, "beta"));
            Check(results.All(r => r.ExitCode == 0) && results.Select(r => r.Stdout.Trim()).SequenceEqual(["alpha", "beta"]),
                "Parent or sibling variables leaked.");
            Check(Environment.GetEnvironmentVariable("CB_ADMIN_TOKEN") == "synthetic-parent", "Parent environment changed.");
        }
        finally { Environment.SetEnvironmentVariable("CB_ADMIN_TOKEN", previous); }
    }

    static async Task OutputLimit()
    {
        var result = await Child(OperatingSystem.IsWindows()
            ? "[Console]::Out.Write(('x'*300000)); [Console]::Error.Write(('y'*300000))"
            : "head -c 300000 /dev/zero | tr '\\000' x; head -c 300000 /dev/zero | tr '\\000' y >&2", "");
        Check(result.ExitCode == 0, "Large output failed.");
        foreach (var (stream, c) in new[] { (result.Stdout, 'x'), (result.Stderr, 'y') })
            Check(stream == new string(c, 256 * 1024) + Environment.NewLine + "[OUTPUT TRUNCATED BY BROKER]", "Unexpected stream boundary.");
    }

    static Task Redaction()
    {
        string[] values = ["fixture", "fixture-extension"];
        foreach (var order in new[] { values, values.Reverse().ToArray() })
            Check(SecretRedactor.Redact("fixture-extension fixture", order) == "[REDACTED] [REDACTED]", "Longer value partially visible.");
        return Task.CompletedTask;
    }
}
