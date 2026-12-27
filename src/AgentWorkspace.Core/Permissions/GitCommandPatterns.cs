using System.Text.RegularExpressions;

namespace AgentWorkspace.Core.Permissions;

/// <summary>Recognises git operations in a shell command line. A heuristic, not a security boundary.</summary>
public static partial class GitCommandPatterns
{
    [GeneratedRegex(@"(?i)\bgit\b[^|;&\n]*\bpush\b")] public static partial Regex Push();
    /// <summary>Commands that create commits or move refs, not only "git commit".</summary>
    [GeneratedRegex(@"(?i)\bgit\b[^|;&\n]*\b(commit|merge|rebase|cherry-pick|revert|tag|reset)\b")] public static partial Regex Commit();
}
