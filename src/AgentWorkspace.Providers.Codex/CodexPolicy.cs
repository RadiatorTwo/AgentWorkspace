using System.Text.RegularExpressions;
using AgentWorkspace.Core.Permissions;

namespace AgentWorkspace.Providers.Codex;

public static partial class CodexPolicy
{
    public static string SandboxMode(PermissionPolicy p) => p.Write == PermissionLevel.Deny ? "read-only" : "workspace-write";
    /// <summary>"untrusted": every command that is not a known-safe read prompts the host. "on-request": sandboxed commands run; leaving the sandbox prompts.</summary>
    public static string ApprovalPolicy(PermissionPolicy p) => p.Commands == PermissionLevel.Allow ? "on-request" : "untrusted";
    public static bool NetworkAccess(PermissionPolicy p) => p.Network == PermissionLevel.Allow && p.Write != PermissionLevel.Deny;

    public static EffectivePolicy Describe(PermissionPolicy p) => new(
    [
        p.Read == PermissionLevel.Deny
            ? new(PermissionCategory.Read, p.Read, PermissionLevel.Allow, EnforcementKind.Unenforceable, "Codex cannot run without read access; the session is refused.")
            : new(PermissionCategory.Read, p.Read, PermissionLevel.Allow, EnforcementKind.Enforced, "Codex sandboxes always permit reading; 'Ask' cannot be applied to reads."),
        p.Write == PermissionLevel.Deny
            ? new(PermissionCategory.Write, p.Write, PermissionLevel.Deny, EnforcementKind.Enforced, "Codex OS sandbox in read-only mode (verified from the thread/start response).")
            : new(PermissionCategory.Write, p.Write, PermissionLevel.Allow, EnforcementKind.Enforced, "Codex OS sandbox in workspace-write mode limited to the session directories. 'Ask' applies only to changes the sandbox would not permit."),
        p.Commands switch
        {
            PermissionLevel.Allow => new(PermissionCategory.Commands, p.Commands, PermissionLevel.Allow, EnforcementKind.Enforced, "Commands run inside the OS sandbox; requests to leave it are shown for approval."),
            PermissionLevel.Ask => new(PermissionCategory.Commands, p.Commands, PermissionLevel.Ask, EnforcementKind.ApprovalGated, "approvalPolicy=untrusted: commands Codex does not classify as safe reads are shown for approval."),
            _ => new(PermissionCategory.Commands, p.Commands, PermissionLevel.Deny, EnforcementKind.ApprovalGated, "approvalPolicy=untrusted and every prompt is declined. Commands Codex classifies as safe reads still run inside the sandbox."),
        },
        NetworkAccess(p)
            ? new(PermissionCategory.Network, p.Network, PermissionLevel.Allow, EnforcementKind.Enforced, "sandbox_workspace_write.network_access=true.")
            : new(PermissionCategory.Network, p.Network, PermissionLevel.Deny, EnforcementKind.Enforced, "Network is disabled in the OS sandbox. 'Ask' is not supported and is treated as Deny."),
        new(PermissionCategory.ExternalDirectories, p.ExternalDirectories, p.ExternalDirectories == PermissionLevel.Allow ? PermissionLevel.Ask : p.ExternalDirectories, EnforcementKind.Advisory,
            "Writes outside the session directories are blocked by the sandbox and prompt for approval. Reads outside the project are NOT restricted by the Codex sandbox."),
        new(PermissionCategory.GitCommit, p.GitCommit, PermissionPolicy.Min(p.GitCommit, p.Commands), EnforcementKind.Advisory, "Pattern match on prompted commands plus role instructions. Not a security boundary."),
        new(PermissionCategory.GitPush, p.GitPush, NetworkAccess(p) ? PermissionPolicy.Min(p.GitPush, p.Commands) : PermissionLevel.Deny, NetworkAccess(p) ? EnforcementKind.Advisory : EnforcementKind.Enforced,
            NetworkAccess(p) ? "Pattern match on prompted commands plus role instructions. Not a security boundary." : "Push requires network, which the sandbox blocks."),
        new(PermissionCategory.Delegation, p.Delegation, PermissionLevel.Deny, EnforcementKind.Enforced, "Codex sessions receive no orchestrator tools. User-configured MCP servers are disabled for the session because their tools run outside the sandbox."),
    ]);

    public sealed record Decision(PermissionCategory Category, PermissionLevel Level, string Reason)
    {
        /// <summary>Identifies the kind of request an "always allow" answer covers within one session.</summary>
        public string GrantKey => $"{Category}|{Reason}";
    }

    public static Decision ClassifyCommand(PermissionPolicy p, string command)
    {
        // Under on-request, a prompt means the command wants to leave the sandbox: never auto-allow.
        var level = p.Commands == PermissionLevel.Allow ? PermissionLevel.Ask : p.Commands;
        if (GitPush().IsMatch(command)) return new(PermissionCategory.GitPush, PermissionPolicy.Min(level, p.GitPush), "git push");
        if (GitCommit().IsMatch(command)) return new(PermissionCategory.GitCommit, PermissionPolicy.Min(level, p.GitCommit), "git commit");
        return new(PermissionCategory.Commands, level, p.Commands == PermissionLevel.Allow ? "command requests to run outside the sandbox" : "shell command");
    }

    public static Decision ClassifyFileChange(PermissionPolicy p) =>
        // A file-change prompt appears when the sandbox would not permit the change by itself.
        new(PermissionCategory.Write, p.Write == PermissionLevel.Allow ? PermissionPolicy.Min(PermissionLevel.Ask, p.ExternalDirectories == PermissionLevel.Deny ? PermissionLevel.Deny : PermissionLevel.Ask) : p.Write, "file change outside sandbox permissions");

    [GeneratedRegex(@"(?i)\bgit\b[^|;&\n]*\bpush\b")] private static partial Regex GitPush();
    [GeneratedRegex(@"(?i)\bgit\b[^|;&\n]*\b(commit|merge|rebase|cherry-pick|revert|tag|reset)\b")] private static partial Regex GitCommit();
}
