using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CredentialBroker.Contracts;
using CredentialBroker.Core;
using CredentialBroker.Infrastructure;

namespace CredentialBroker.BrokerHost;

public sealed class BackupService(string home, BrokerRuntime runtime, EncryptedFileSecretStore vault,
    IAuditSink audit, TimeProvider? clock = null)
{
    private sealed record Policy(string Directory, BackupRecipient[] Keys, string? LastFile = null,
        DateTimeOffset? LastBackup = null, DateTimeOffset? Verified = null);
    private sealed record Schedule(string Revision, string Interval, DateTimeOffset Next, DateTime Stamp);
    private readonly string file = Path.Combine(home, "vault", "backups.sealed");
    private readonly SemaphoreSlim gate = new(1, 1);
    private Schedule? schedule;
    // Refuse rollback to an older, still authentic file within this broker session.
    private string? pinnedRevision;
    private string Pin(string revision)
    {
        if ((pinnedRevision ??= revision) != revision) throw Changed();
        return revision;
    }
    private bool failed;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    private DateTime Stamp => File.GetLastWriteTimeUtc(Path.Combine(home, "vault", "vault.json"));
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string Fingerprint(string key) => Hash(Encoding.ASCII.GetBytes(key))[..32];
    private static BrokerException Invalid() => new("invalid_backup", "Check the backup, destination, credentials and key.");
    private static BrokerException Changed() => new("backup_changed", "Reload backup settings and check authorized recipients.");

    private async Task<(Policy Policy, string Revision)> Read(CancellationToken ct)
    {
        if (!File.Exists(file)) return (new("", []), Pin("initial"));
        try
        {
            var bytes = await ReadLimited(file, 16384, ct);
            var plain = await vault.BackupSettingsAsync(bytes, false, ct);
            return (JsonSerializer.Deserialize<Policy>(plain) ?? throw Invalid(), Pin(Hash(bytes)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw Changed(); }
    }

    private async Task Check(string revision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((await Read(ct)).Revision != revision) throw Changed();
    }

    private async Task<string> Save(Policy policy, string revision, CancellationToken ct)
    {
        var bytes = await vault.BackupSettingsAsync(JsonSerializer.SerializeToUtf8Bytes(policy), true, ct);
        await Check(revision, ct);
        await WriteAtomic(file, bytes, true, ct);
        return pinnedRevision = Hash(bytes);
    }

    public async Task<BackupStatus> Status(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var (p, rev) = await Read(ct);
            if (schedule?.Revision != rev) schedule = null;
            return new(rev, p.Directory, p.Keys, p.LastFile, p.LastBackup, p.Verified, schedule?.Interval, schedule?.Next, failed);
        }
        catch (BrokerException) { schedule = null; return new("invalid", "", [], Failed:true); }
        finally { gate.Release(); }
    }

    private static string Full(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Length > 240 ||
            path.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw Invalid();
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && (full.StartsWith(@"\\?\") || full.StartsWith(@"\\.\") || full[2..].Contains(':')))
            throw Invalid();
        return full;
    }

    private static string Folder(string? path)
    {
        var full = Full(path);
        for (var dir = new DirectoryInfo(full); dir != null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw Invalid();
        return full;
    }

    private static async Task<byte[]> ReadLimited(string path, int max, CancellationToken ct)
    {
        var full = Full(path);
        Folder(Path.GetDirectoryName(full));
        if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) throw Invalid();
        await using var stream = File.OpenRead(full);
        if (stream.Length < 1 || stream.Length > max) throw Invalid();
        var result = new byte[stream.Length];
        await stream.ReadExactlyAsync(result, ct);
        return result;
    }

    private static async Task WriteAtomic(string path, byte[] bytes, bool replace, CancellationToken ct)
    {
        var directory = Folder(Path.GetDirectoryName(path));
        var temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".part");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                await stream.WriteAsync(bytes, ct);
                stream.Flush(true);
            }
            ct.ThrowIfCancellationRequested();
            Folder(directory);
            File.Move(temp, path, replace);
        }
        finally { File.Delete(temp); }
    }

    private Task Log(string action, string result, string subject) =>
        audit.WriteAsync(new(Guid.NewGuid().ToString("N"), Now, "backup." + action, "local-admin",
            null, null, null, null, null, null, result, new Dictionary<string,string?> { ["scope"] = subject }), CancellationToken.None);

    public async Task<BackupResult> Execute(BackupRequest input, CancellationToken ct)
    {
        var action = input.Action;
        if (action is not ("generate" or "verify" or "add" or "remove" or "directory" or "create" or "password" or
            "preview" or "restore" or "schedule" or "stop" or "delete")) throw Invalid();
        if (!await gate.WaitAsync(0, ct)) throw new BrokerException("identity_busy", "Another backup action is active.");
        var subject = "";
        try
        {
            var (p, rev) = await Read(ct);
            if (input.Fingerprint != null && action is not ("add" or "remove") ||
                input.Directory != null && action is not ("directory" or "generate") ||
                input.Password != null && action is not ("password" or "generate" or "add" or "verify" or "preview" or "restore") ||
                input.Archive != null && action is not ("delete" or "preview" or "restore") ||
                input.KeyFile != null && action is not ("verify" or "add" or "preview" or "restore") ||
                (input.Selection != null || input.Digest != null) && action != "restore" ||
                input.Interval != null && action != "schedule") throw Invalid();
            if (input.Revision != rev) throw Changed();
            if (schedule?.Revision != rev) schedule = null;
            if (action is "create" or "schedule" && p.Keys.Length == 0) throw Invalid();
            if (action is "generate" or "password" && (input.Password?.Trim().Length ?? 0) < 16) throw Invalid();
            var target = action switch
            {
                "directory" or "generate" => Full(input.Directory),
                "preview" or "restore" or "delete" => Full(input.Archive),
                "verify" or "add" => Full(input.KeyFile),
                _ => p.Directory
            };
            var keyScope = action switch
            {
                "add" when input.Fingerprint is { Length:62 } key && key.StartsWith("age1", StringComparison.Ordinal) =>
                    Fingerprint(key),
                "add" => throw Invalid(),
                "remove" => p.Keys.SingleOrDefault(k => k.Fingerprint == input.Fingerprint)?.Fingerprint ?? throw Invalid(),
                "password" => "scrypt",
                "create" or "schedule" => string.Join(" ", p.Keys.Select(k => k.Fingerprint)),
                _ => ""
            };
            if (action == "schedule" && input.Interval is not ("daily" or "weekly" or "change")) throw Invalid();
            var scope = new { action, target, keyScope, rev, input.Digest, input.Selection, input.Interval, input.KeyFile };
            subject = Hash(JsonSerializer.SerializeToUtf8Bytes(scope))[..24];
            var summary = $"Backup {action} {(action == "schedule" ? input.Interval : "")} · {subject} · {keyScope} · {target}";
            await runtime.AuthorizeBackupAsync(summary, ct);
            await Check(rev, ct);
            await Log(action, "authorized", subject);
            var result = await Perform(input, p, rev, target, ct);
            await Log(action, "completed", subject);
            return result;
        }
        catch (Exception ex)
        {
            await Log(action, "failed", subject);
            if (ex is BrokerException or OperationCanceledException) throw;
            throw Invalid();
        }
        finally { gate.Release(); }
    }

    private async Task<BackupResult> Perform(BackupRequest input, Policy p, string rev, string target, CancellationToken ct)
    {
        var action = input.Action;
        switch (action)
        {
            case "generate":
                var output = Path.Combine(Folder(target), $"CredBroker-{Guid.NewGuid():N}.key.age");
                Full(output);
                var generated = await AgeTool.Run("generate", input.Password, null, null, null, ct);
                var pub = Encoding.ASCII.GetString(await AgeTool.Run("verify", input.Password, generated, null, null, ct));
                await WriteAtomic(output, generated, false, ct);
                return new(action, output, Digest:pub, KeyFingerprint:Fingerprint(pub));
            case "verify":
            case "add":
                var key = await ReadLimited(target, 16384, ct);
                string publicKey;
                try { publicKey = Encoding.ASCII.GetString(await AgeTool.Run("verify", input.Password, key, null, null, ct)); }
                finally { CryptographicOperations.ZeroMemory(key); }
                if (action == "verify") return new(action, target, Digest:publicKey, KeyFingerprint:Fingerprint(publicKey));
                if (input.Fingerprint != publicKey || p.Keys.Length >= 4 || p.Keys.Any(k => k.PublicKey == publicKey)) throw Invalid();
                p = p with { Keys = [..p.Keys, new(publicKey, Fingerprint(publicKey))] };
                break;
            case "remove":
                p = p with { Keys = p.Keys.Where(k => k.Fingerprint != input.Fingerprint).ToArray() };
                break;
            case "directory":
                p = p with { Directory = Folder(target) };
                break;
            case "password":
            case "create":
                return await Create(p, rev, action == "password" ? input.Password : null, ct);
            case "preview":
            case "restore":
                return await Recover(input, p, rev, target, ct);
            case "schedule":
                Folder(p.Directory);
                schedule = new(rev, input.Interval!, Now.AddDays(input.Interval == "weekly" ? 7 : 1), Stamp);
                failed = false;
                return new(action);
            case "stop":
                schedule = null;
                return new(action);
            case "delete":
                if (target != p.LastFile || Folder(Path.GetDirectoryName(target)) != Path.TrimEndingDirectorySeparator(p.Directory)
                    || !Path.GetFileName(target).StartsWith("CredBroker-", StringComparison.Ordinal) || !target.EndsWith(".cbbak"))
                    throw Invalid();
                File.Delete(target);
                p = p with { LastFile = null, LastBackup = null };
                break;
        }
        await Save(p, rev, ct);
        schedule = null;
        return new(action);
    }

    private async Task<BackupResult> Create(Policy p, string rev, string? password, CancellationToken ct)
    {
        var path = Path.Combine(Folder(p.Directory), $"CredBroker-{Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.cbbak");
        Full(path);
        var recipients = password == null ? p.Keys.Select(k => k.PublicKey).ToArray() : [];
        if (recipients.Length == 0 && password == null) throw Invalid();
        var plain = await runtime.WithStableVaultAsync((profiles, prefs) => vault.SnapshotAsync(profiles, prefs, ct), ct);
        byte[] cipher;
        try { cipher = await AgeTool.Run("encrypt", password, null, recipients, plain, ct); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        await Check(rev, ct);
        await WriteAtomic(path, cipher, false, ct);
        var next = await Save(p with { LastFile = path, LastBackup = Now }, rev, ct);
        if (schedule != null) schedule = schedule with { Revision = next };
        failed = false;
        return new("create", path);
    }

    private async Task<BackupResult> Recover(BackupRequest input, Policy p, string rev, string target, CancellationToken ct)
    {
        var bytes = await ReadLimited(target, AgeTool.Limit, ct);
        var digest = Hash(bytes);
        var commit = input.Action == "restore";
        if (commit && input.Digest != digest) throw Changed();
        var key = string.IsNullOrEmpty(input.KeyFile) ? null : await ReadLimited(input.KeyFile, 16384, ct);
        byte[] plain;
        try { plain = await AgeTool.Run("decrypt", input.Password, key, null, bytes, ct); }
        finally { if (key != null) CryptographicOperations.ZeroMemory(key); }
        try
        {
            await Check(rev, ct);
            var result = await runtime.WithStableVaultAsync((_, _) =>
                vault.RecoverAsync(plain, digest, input.Selection, commit, ct), ct);
            if (commit)
            {
                var next = await Save(p with { Verified = Now }, rev, ct);
                if (schedule != null) schedule = schedule with { Revision = next };
            }
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // The timer is the only caller. Neither MCP nor the admin API can trigger
    // this path. A signed settings file alone can never arm the schedule.
    public async Task Run(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(ct)) await Tick(ct);
    }

    internal async Task Tick(CancellationToken ct)
    {
        if (!await gate.WaitAsync(0, ct)) return;
        try
        {
            if (schedule is not { } rule) return;
            var stamp = Stamp;
            if (Now < rule.Next && !(rule.Interval == "change" && rule.Stamp != stamp)) return;
            var (p, rev) = await Read(ct);
            if (rev != rule.Revision) throw Changed();
            await Log("scheduled", "authorized", rev);
            await Create(p, rev, null, ct);
            schedule = rule with { Revision = schedule!.Revision, Next = Now.AddDays(rule.Interval == "weekly" ? 7 : 1), Stamp = stamp };
            await Log("scheduled", "completed", rev);
        }
        catch (Exception)
        {
            failed = true;
            schedule = null;
            try { await Log("scheduled", "failed", ""); } catch (IOException) { }
        }
        finally { gate.Release(); }
    }
}
