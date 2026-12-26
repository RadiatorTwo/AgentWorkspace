using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.Claude;

/// <summary>Maps the permission policy onto Claude Code mechanisms and classifies host-answered tool prompts.</summary>
public static partial class ClaudePolicy
{
    public const string OrchestratorServer = "orchestrator";
    public static readonly string[] WriteTools = ["Write", "Edit", "MultiEdit", "NotebookEdit"];
    public static readonly string[] CommandTools = ["Bash", "PowerShell", "BashOutput", "KillShell", "Monitor"];
    public static readonly string[] NetworkTools = ["WebFetch", "WebSearch"];
    public static readonly string[] ReadTools = ["Read", "Glob", "Grep", "LS", "NotebookRead"];
    /// <summary>Claude Code's own sub-agent tools. Delegation must go through the orchestrator, so these are always removed.</summary>
    public static readonly string[] NativeDelegationTools = ["Agent", "Task", "Workflow"];

    /// <summary>Tools removed from the session entirely (enforced by the CLI) for denied categories.</summary>
    public static IReadOnlyList<string> DisallowedTools(PermissionPolicy p)
    {
        var list = new List<string>(NativeDelegationTools);
        if (p.Write == PermissionLevel.Deny) list.AddRange(WriteTools);
        if (p.Commands == PermissionLevel.Deny) list.AddRange(CommandTools);
        if (p.Network == PermissionLevel.Deny) list.AddRange(NetworkTools);
        if (p.Read == PermissionLevel.Deny) list.AddRange(ReadTools);
        return list;
    }

    public static EffectivePolicy Describe(PermissionPolicy p)
    {
        EffectivePermission Tool(PermissionCategory c, string tools) => p.Get(c) == PermissionLevel.Deny
            ? new(c, PermissionLevel.Deny, PermissionLevel.Deny, EnforcementKind.Enforced, $"Tools removed via --disallowedTools ({tools}).")
            : new(c, p.Get(c), p.Get(c), EnforcementKind.ApprovalGated, "Prompts are answered by this application (stream-json can_use_tool). Claude Code decides which calls need a prompt; project-level allow rules in .claude/settings*.json can pre-approve calls.");
        return new EffectivePolicy(
        [
            p.Read == PermissionLevel.Deny
                ? new(PermissionCategory.Read, p.Read, PermissionLevel.Deny, EnforcementKind.Enforced, "Read tools removed via --disallowedTools.")
                : new(PermissionCategory.Read, p.Read, PermissionLevel.Allow, EnforcementKind.ApprovalGated, "Reads inside the working directories are not prompted by Claude Code; 'Ask' cannot be applied to them."),
            Tool(PermissionCategory.Write, "Write, Edit, NotebookEdit"),
            Tool(PermissionCategory.Commands, "Bash, PowerShell"),
            Tool(PermissionCategory.Network, "WebFetch, WebSearch"),
            new(PermissionCategory.ExternalDirectories, p.ExternalDirectories, p.ExternalDirectories, EnforcementKind.ApprovalGated, "File-tool paths outside the session directories are checked by this application when Claude Code prompts. Shell commands can still reach other paths if commands are allowed."),
            new(PermissionCategory.GitCommit, p.GitCommit, PermissionPolicy.Min(p.GitCommit, p.Commands), EnforcementKind.Advisory, "Pattern match on prompted shell commands plus role instructions. Not a security boundary."),
            new(PermissionCategory.GitPush, p.GitPush, PermissionPolicy.Min(p.GitPush, p.Commands), EnforcementKind.Advisory, "Pattern match on prompted shell commands plus role instructions. Not a security boundary."),
            p.Delegation == PermissionLevel.Deny
                ? new(PermissionCategory.Delegation, p.Delegation, PermissionLevel.Deny, EnforcementKind.Enforced, "No orchestrator MCP server is attached; native sub-agent tools are removed.")
                : new(PermissionCategory.Delegation, p.Delegation, p.Delegation, EnforcementKind.Enforced, "Orchestrator MCP tools only, scoped by a per-session token; native sub-agent tools are removed."),
        ]);
    }

    public sealed record Classification(PermissionCategory Category, PermissionLevel Level, string Summary, string Reason, string? Scope = null)
    {
        /// <summary>Identifies the kind of request an "always allow" answer covers within one session.</summary>
        public string GrantKey => $"{Category}|{Reason}|{Scope}";
    }

    /// <summary>Decides how a prompted tool call is handled. The most restrictive applicable level wins.</summary>
    public static Classification Classify(PermissionPolicy p, string toolName, JsonElement input, IReadOnlyList<string> allowedRoots)
    {
        string Str(string name) => input.ValueKind == JsonValueKind.Object && input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        if (toolName.StartsWith("mcp__" + OrchestratorServer + "__", StringComparison.Ordinal))
            return new(PermissionCategory.Delegation, p.Delegation, toolName, "orchestrator tool");
        if (toolName.StartsWith("mcp__", StringComparison.Ordinal))
            return new(PermissionCategory.Commands, PermissionPolicy.Min(p.Commands, PermissionLevel.Ask), toolName, "external MCP tool", toolName);

        var path = Str("file_path"); if (path.Length == 0) path = Str("path"); if (path.Length == 0) path = Str("notebook_path");
        var outside = path.Length > 0 && Path.IsPathRooted(path) && !SafeWithin(allowedRoots, path);

        if (WriteTools.Contains(toolName))
        {
            var level = outside ? PermissionPolicy.Min(p.Write, p.ExternalDirectories) : p.Write;
            return new(outside ? PermissionCategory.ExternalDirectories : PermissionCategory.Write, level, $"{toolName} {path}", outside ? "write outside the session directories" : "file write");
        }
        if (ReadTools.Contains(toolName))
        {
            var level = outside ? PermissionPolicy.Min(p.Read, p.ExternalDirectories) : p.Read;
            return new(outside ? PermissionCategory.ExternalDirectories : PermissionCategory.Read, level, $"{toolName} {path}", outside ? "read outside the session directories" : "file read");
        }
        if (CommandTools.Contains(toolName))
        {
            var cmd = Str("command");
            var level = p.Commands; var cat = PermissionCategory.Commands; var reason = "shell command";
            if (GitPush().IsMatch(cmd)) { level = PermissionPolicy.Min(level, p.GitPush); cat = PermissionCategory.GitPush; reason = "git push"; }
            else if (GitCommit().IsMatch(cmd)) { level = PermissionPolicy.Min(level, p.GitCommit); cat = PermissionCategory.GitCommit; reason = "git commit"; }
            return new(cat, level, cmd.Length > 400 ? cmd[..400] + "…" : cmd, reason);
        }
        if (NetworkTools.Contains(toolName))
            return new(PermissionCategory.Network, p.Network, $"{toolName} {Str("url")}{Str("query")}", "network access");
        // Unknown tool: never auto-allow.
        return new(PermissionCategory.Commands, PermissionPolicy.Min(p.Commands, PermissionLevel.Ask), toolName, "unclassified tool", toolName);
    }

    private static bool SafeWithin(IReadOnlyList<string> roots, string path)
    {
        try { return PathCanonicalizer.IsWithinAny(roots, path); } catch (Exception) { return false; }
    }

    [GeneratedRegex(@"(?i)\bgit\b[^|;&\n]*\bpush\b")] private static partial Regex GitPush();
    [GeneratedRegex(@"(?i)\bgit\b[^|;&\n]*\b(commit|merge|rebase|cherry-pick|revert|tag|reset)\b")] private static partial Regex GitCommit();
}
