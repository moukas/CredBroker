namespace CredentialBroker.Contracts;

public sealed record BackupRequest(string Action, string Revision, string? Directory = null, string? KeyFile = null,
    string? Archive = null, string? Password = null, string? Fingerprint = null, string? Selection = null,
    string? Digest = null, string? Interval = null);
public sealed record BackupRecipient(string PublicKey, string Fingerprint);
public sealed record BackupStatus(string Revision, string Directory, BackupRecipient[] Recipients,
    string? LastFile = null, DateTimeOffset? LastBackup = null, DateTimeOffset? LastVerified = null,
    string? Interval = null, DateTimeOffset? Next = null, bool Failed = false);
public sealed record BackupResult(string Action, string? Path = null, int Count = 0, string? Digest = null,
    string[]? References = null, string[]? Conflicts = null, string? Profiles = null, SecurityPreferences? Security = null, string? KeyFingerprint = null);
