using System.Collections.Concurrent;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.SmokeTests;

internal static class ConcurrencyChecks
{
    const string Resource = "ghes/dev/project-a";

    public static void Register(List<(string Name, Func<Task> Run)> tests)
    {
        tests.Add(("Concurrent clients keep independent grants and idempotency keys", IndependentClients));
        tests.Add(("Conflicting concurrent requests have one winning payload", ConflictingRequests));
        tests.Add(("Many independent grants for one session remain usable", ManyGrants));
        tests.Add(("Rotation during metadata lookup prevents a stale grant", RotateInFlight));
        foreach (var reason in new[] { "release", "expiry", "client revocation" })
            tests.Add(($"Running {reason} isolates other clients", () => StopIsolation(reason)));
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static BrokerRuntime Create(IProcessRunner runner, MutableTimeProvider time) =>
        new(new FakeRegistry(), new DefaultPolicyEngine(), new MemorySecretStore(),
            runner, new MemoryAuditSink(), time);

    static AccessRequestInput Input(string session, string key, int ttl = 600) =>
        new(session, Resource, ["process.run"], ttl, DeliveryMode.ProcessEnv, "test", key);

    static async Task<T[]> Together<T>(int count, Func<int, Task<T>> action)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
        {
            await start.Task;
            return await action(i);
        })).ToArray();
        start.SetResult();
        return await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
    }

    static async Task IndependentClients()
    {
        var runtime = Create(new CaptureProcessRunner(), new MutableTimeProvider());
        const int clients = 24;
        var sessions = await Together(clients, i =>
            runtime.OpenSessionAsync($"peer|client:{i}", new OpenSessionInput("demo")));
        var results = await Together(clients * 4, i =>
            runtime.RequestAccessAsync($"peer|client:{i % clients}",
                Input(sessions[i % clients].SessionId, "shared-key")));
        Check(results.Select(r => r.RequestId).Distinct().Count() == clients, "Requests crossed client boundaries.");
        Check(results.Select(r => r.GrantId).Distinct().Count() == clients, "Grants crossed client boundaries.");
        for (var i = 0; i < clients; i++)
        {
            Check(results[i].State == AccessRequestState.Approved && results[i].GrantId != null, "Missing grant.");
            for (var j = 1; j < 4; j++)
                Check(results[i].GrantId == results[i + j * clients].GrantId, "Retry created another grant.");
            try
            {
                runtime.GetAccessStatus($"peer|client:{(i + 1) % clients}", new AccessStatusInput(results[i].GrantId!));
                throw new Exception("Foreign client read a grant.");
            }
            catch (BrokerException ex) when (ex.Code == "principal_mismatch") { }
        }
    }

    static async Task ConflictingRequests()
    {
        var runtime = Create(new CaptureProcessRunner(), new MutableTimeProvider());
        var session = await runtime.OpenSessionAsync("agent", new OpenSessionInput("demo"));
        var outcomes = await Together(32, async i =>
        {
            try
            {
                var result = await runtime.RequestAccessAsync("agent", Input(session.SessionId, "conflict", i % 2 == 0 ? 600 : 601));
                return (Variant: i % 2, Result: result);
            }
            catch (BrokerException ex) when (ex.Code == "idempotency_conflict")
            {
                return (Variant: i % 2, Result: (AccessRequestOutput?)null);
            }
        });
        var winners = outcomes.Where(x => x.Result != null).ToArray();
        Check(winners.Length == 16 && winners.Select(x => x.Variant).Distinct().Count() == 1,
            "Conflicting payloads did not resolve to one winner.");
        Check(winners.Select(x => x.Result!.RequestId).Distinct().Count() == 1 &&
              winners.Select(x => x.Result!.GrantId).Distinct().Count() == 1, "Winning retries diverged.");
    }

    static async Task ManyGrants()
    {
        var runtime = Create(new CaptureProcessRunner(), new MutableTimeProvider());
        var session = await runtime.OpenSessionAsync("agent", new OpenSessionInput("demo"));
        var grants = await Together(64, i => runtime.RequestAccessAsync("agent",
            Input(session.SessionId, $"request-{i}")));
        Check(grants.All(g => g.State == AccessRequestState.Approved && g.GrantId != null),
            "An independent grant was not approved.");
        Check(grants.Select(g => g.GrantId).Distinct().Count() == grants.Length,
            "Independent requests shared a grant.");
        var runs = await Together(grants.Length, i =>
            runtime.RunProcessAsync("agent", new ProcessRunInput(grants[i].GrantId!)));
        Check(runs.Select(r => r.ExecutionId).Distinct().Count() == runs.Length,
            "Independent grants shared an execution.");
        for (var i = 0; i < grants.Length; i++)
        {
            try
            {
                await runtime.RunProcessAsync("agent", new ProcessRunInput(grants[i].GrantId!));
                throw new Exception("A consumed grant was reused.");
            }
            catch (BrokerException ex) when (ex.Code == "grant_consumed") { }
        }
    }

    sealed class PausedStore : ISecretStore
    {
        readonly MemorySecretStore inner = new();
        public readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<SecretMetadata?> GetMetadataAsync(string reference, CancellationToken ct)
        {
            var snapshot = await inner.GetMetadataAsync(reference, ct);
            Paused.TrySetResult();
            await Resume.Task.WaitAsync(ct);
            return snapshot;
        }
        public Task PutAsync(SecretMetadata m, string value, CancellationToken ct) => inner.PutAsync(m, value, ct);
        public Task PutIfAbsentAsync(SecretMetadata m, string value, CancellationToken ct) => inner.PutIfAbsentAsync(m, value, ct);
        public Task DeleteAsync(string reference, CancellationToken ct) => inner.DeleteAsync(reference, ct);
        public Task<string> ResolveAsync(string reference, CancellationToken ct) => inner.ResolveAsync(reference, ct);
    }

    static async Task RotateInFlight()
    {
        var store = new PausedStore();
        var profile = new FakeRegistry().Find(Resource)!;
        var registry = new SingleResourceRegistry(profile with { ProcessProfile = profile.ProcessProfile! with {
            StaticSecretBindings = new Dictionary<string, string> { ["TOKEN"] = "demo/token" }
        } });
        var broker = new BrokerRuntime(registry, new DefaultPolicyEngine(), store, new CaptureProcessRunner(), new MemoryAuditSink());
        await broker.PutSecretAsync(new("demo/token", "first", "demo"));
        var session = await broker.OpenSessionAsync("agent", new("demo"));
        var request = broker.RequestAccessAsync("agent", Input(session.SessionId, "retry"));
        await store.Paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await broker.PutSecretAsync(new("demo/token", "second", "demo", 60));
        store.Resume.SetResult();
        try { await request; throw new Exception("Stale metadata was accepted."); }
        catch (BrokerException e) when (e.Code == "profile_changed") { }
        Check(broker.Snapshot().Access.Grants.Length == 0, "Stale grant survived rotation.");
        var retry = await broker.RequestAccessAsync("agent", Input(session.SessionId, "retry"));
        Check(retry.GrantId != null && retry.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(60), "Retry ignored the new lifetime.");
    }

    sealed class GatedRunner : IProcessRunner
    {
        readonly ConcurrentDictionary<string, TaskCompletionSource> started = new();
        readonly ConcurrentDictionary<string, TaskCompletionSource> finish = new();
        readonly ConcurrentDictionary<string, byte> stopped = new();
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Started(string id) => started.GetOrAdd(id, _ => Signal()).Task;
        public void Finish(string id) => finish.GetOrAdd(id, _ => Signal()).TrySetResult();
        public bool Stopped(string id) => stopped.ContainsKey(id);
        public async Task<ProcessResult> RunAsync(string executionId, ProcessSpec spec, CancellationToken cancellationToken = default)
        {
            started.GetOrAdd(executionId, _ => Signal()).TrySetResult();
            await finish.GetOrAdd(executionId, _ => Signal()).Task.WaitAsync(cancellationToken);
            return new ProcessResult(0, "done", "");
        }
        public Task StopAsync(string executionId, CancellationToken cancellationToken = default)
        {
            stopped.TryAdd(executionId, 0);
            return Task.CompletedTask;
        }
    }

    static async Task StopIsolation(string reason)
    {
        var runner = new GatedRunner();
        var time = new MutableTimeProvider();
        var runtime = Create(runner, time);
        var sessions = await Together(2, i => runtime.OpenSessionAsync($"agent-{i}", new OpenSessionInput("demo")));
        var grants = await Together(2, i => runtime.RequestAccessAsync($"agent-{i}",
            Input(sessions[i].SessionId, "key", i == 0 ? 30 : 600)));
        var runs = await Together(2, i => runtime.RunProcessAsync($"agent-{i}", new ProcessRunInput(grants[i].GrantId!)));
        await Task.WhenAll(runs.Select(r => runner.Started(r.ExecutionId))).WaitAsync(TimeSpan.FromSeconds(10));
        if (reason == "release")
            await runtime.ReleaseGrantAsync("agent-0", new ReleaseGrantInput(grants[0].GrantId!));
        else if (reason == "expiry")
        {
            time.Current = time.Current.AddSeconds(31);
            await runtime.SweepExpiredAsync();
        }
        else
            await runtime.RevokeClientAsync("agent-0");

        async Task<ExecutionRecordView> Terminal(int i)
        {
            for (var attempt = 0; attempt < 500; attempt++)
            {
                var status = runtime.GetExecutionStatus($"agent-{i}", new ExecutionStatusInput(runs[i].ExecutionId));
                if (status.State is not (ExecutionState.Starting or ExecutionState.Running)) return status;
                await Task.Delay(10);
            }
            throw new Exception("Execution did not terminate.");
        }
        Check((await Terminal(0)).State == ExecutionState.Cancelled, "Target execution was not cancelled.");
        Check(!runner.Stopped(runs[1].ExecutionId), "Other client's process was stopped.");
        Check(runtime.GetExecutionStatus("agent-1", new ExecutionStatusInput(runs[1].ExecutionId)).State == ExecutionState.Running,
            "Other client's execution stopped.");
        runner.Finish(runs[1].ExecutionId);
        Check((await Terminal(1)).State == ExecutionState.Completed, "Other client's execution was cancelled.");
    }
}
