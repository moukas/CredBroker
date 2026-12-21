namespace CredentialBroker.Contracts;

public static class ThreadHosts
{
    public static bool Supported(string? id) => id is "codex" or "claude" or "vscode" or "opencode" or "copilot" or "custom";

    public static string Display(string? id) => id switch
    {
        "codex" => "Codex", "claude" => "Claude Code", "vscode" => "VS Code",
        "opencode" => "OpenCode", "copilot" => "GitHub Copilot SDK", "custom" => "MCP adapter",
        _ => ""
    };

    public static bool ValidId(string? value) => value is { Length: > 0 and <= 80 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public static bool Uuid(string? value) => Guid.TryParseExact(value, "D", out var guid)
        && guid != Guid.Empty && guid.ToString("D") == value;
}

public sealed record HostThreadInput(string Host, string ThreadId);
public sealed record ClaudeCall(string CallId, string Tool, string? Session = null);
