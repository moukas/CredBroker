namespace CredentialBroker.Contracts;

// Public requests contain descriptions and selectors only. No value, command or filesystem path.
public sealed record CredentialProposal(string SessionId, string Source, string? ResourceId = null,
    string? Service = null, string? Name = null, BrokerEnvironment? Environment = null,
    string? Kind = null, string? EnvKey = null, bool ModelExposed = false,
    int Length = 24, string Policy = "strong", string? Purpose = null,
    ProjectSelection? Selection = null);
public sealed record ProjectSelection(string File, int Line, int Column, int Count);
public sealed record ProposalStatus(string RequestId, string State, DateTimeOffset Deadline, string? ResourceId = null);
public sealed record ProposalView(string Source, string? EnvKey, bool ModelExposed, int Length, string Policy,
    string Service, string Name, bool Replace, bool ConfiguredFile, bool CheckOnly, ProjectSelection? Selection);

// Only the local approval UI can supply these fields.
public sealed record ProposalApproval(string Id, string? Executable, string[] Arguments, string? FileContent, bool CheckOnly);
