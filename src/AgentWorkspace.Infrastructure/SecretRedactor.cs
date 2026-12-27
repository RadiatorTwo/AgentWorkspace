using System.Text.RegularExpressions;
using AgentWorkspace.Core.Abstractions;

namespace AgentWorkspace.Infrastructure;

public sealed partial class SecretRedactor : ISecretRedactor
{
    /// <summary>Shorter secrets are not redacted: replacing them would garble ordinary text.</summary>
    public const int MinimumLength = 8;
    private readonly List<string> _literals = [];
    private readonly Lock _gate = new();

    /// <summary>Registers a concrete secret (e.g. an MCP bearer token) so it never reaches logs or exports.</summary>
    public void Register(string secret)
    {
        if (secret.Length < MinimumLength) return;
        lock (_gate) _literals.Add(secret);
    }

    public string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        lock (_gate) foreach (var s in _literals) text = text.Replace(s, "[REDACTED]", StringComparison.Ordinal);
        text = TokenPattern().Replace(text, "[REDACTED]");
        text = BearerPattern().Replace(text, "$1[REDACTED]");
        text = KeyValuePattern().Replace(text, "$1$2[REDACTED]");
        return text;
    }

    [GeneratedRegex(@"\b(sk-ant-[A-Za-z0-9_\-]{16,}|sk-[A-Za-z0-9_\-]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,}|AKIA[0-9A-Z]{16}|eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,})")]
    private static partial Regex TokenPattern();
    [GeneratedRegex(@"(?i)(bearer\s+)[A-Za-z0-9_\-\.=]{12,}")]
    private static partial Regex BearerPattern();
    [GeneratedRegex(@"(?i)\b((?:api[_-]?key|secret|password|passwd|access[_-]?token|refresh[_-]?token|auth[_-]?token|client[_-]?secret)\w*)(""?\s*[:=]\s*""?)[^\s""',;]{6,}")]
    private static partial Regex KeyValuePattern();
}
