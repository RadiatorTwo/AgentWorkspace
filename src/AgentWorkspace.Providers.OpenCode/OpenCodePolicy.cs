using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.OpenCode;

/// <summary>Maps the permission policy onto OpenCode policy entries and classifies its permission requests.</summary>
public static class OpenCodePolicy
{
    public static EffectivePolicy Describe(PermissionPolicy p)
    {
        const string denied = "OpenCode policy entry denies the tool; the host also rejects the request.";
        const string gated = "OpenCode asks the host before every action; the host answers from this policy. A project opencode.json that redefines the build agent's permissions may weaken this.";
        EffectivePermission Item(PermissionCategory c) => p.Get(c) == PermissionLevel.Deny
            ? new(c, PermissionLevel.Deny, PermissionLevel.Deny, EnforcementKind.Enforced, denied)
            : new(c, p.Get(c), p.Get(c), EnforcementKind.ApprovalGated, gated);
        EffectivePermission Git(PermissionCategory c) => p.Commands == PermissionLevel.Deny
            ? new(c, p.Get(c), PermissionLevel.Deny, EnforcementKind.Enforced, denied)
            : new(c, p.Get(c), PermissionPolicy.Min(p.Get(c), p.Commands), EnforcementKind.Advisory, "Pattern match on the command. Not a security boundary.");
        return new(
        [
            Item(PermissionCategory.Read),
            Item(PermissionCategory.Write),
            Item(PermissionCategory.Commands),
            Item(PermissionCategory.Network),
            Item(PermissionCategory.ExternalDirectories),
            Git(PermissionCategory.GitCommit),
            Git(PermissionCategory.GitPush),
            Item(PermissionCategory.Delegation),
        ]);
    }

    public sealed record Decision(PermissionCategory Category, PermissionLevel Level, string Reason)
    {
        /// <summary>Identifies the kind of request an "always allow" answer covers within one session.</summary>
        public string GrantKey => $"{Category}|{Reason}";
    }

    /// <summary>Decides how a session/request_permission request is answered. The first matching rule wins; an unrecognised tool is always denied.</summary>
    /// <param name="orchestratorMcpName">Name of the attached orchestrator MCP server; null when the session has none.</param>
    public static Decision Classify(PermissionPolicy p, string kind, string toolName, string command, IReadOnlyList<string> paths, IReadOnlyList<string> sessionDirectories, string? orchestratorMcpName)
    {
        if (orchestratorMcpName != null && toolName.StartsWith(orchestratorMcpName + "_", StringComparison.Ordinal))
            return new(PermissionCategory.Delegation, p.Delegation, "orchestrator tool");
        if (kind == "execute")
        {
            if (GitCommandPatterns.Push().IsMatch(command)) return new(PermissionCategory.GitPush, PermissionPolicy.Min(p.Commands, p.GitPush), "git push");
            if (GitCommandPatterns.Commit().IsMatch(command)) return new(PermissionCategory.GitCommit, PermissionPolicy.Min(p.Commands, p.GitCommit), "git commit");
            return new(PermissionCategory.Commands, p.Commands, "shell command");
        }
        var decision = kind switch
        {
            "read" or "search" => new Decision(PermissionCategory.Read, p.Read, "file read"),
            "edit" or "delete" or "move" => new Decision(PermissionCategory.Write, p.Write, "file write"),
            _ when kind == "fetch" || toolName == "websearch" => new Decision(PermissionCategory.Network, p.Network, "network access"),
            _ => new Decision(PermissionCategory.Commands, PermissionLevel.Deny, $"unrecognised tool {toolName}"),
        };
        return paths.All(path => IsInside(sessionDirectories, path))
            ? decision
            : new(PermissionCategory.ExternalDirectories, PermissionPolicy.Min(decision.Level, p.ExternalDirectories), $"{decision.Reason} outside the session directories");
    }

    /// <summary>Resources of the "tool.use" policy entries that hard-deny what the policy denies.</summary>
    public static IReadOnlyList<string> DeniedResources(PermissionPolicy p)
    {
        var list = new List<string>();
        if (p.Read == PermissionLevel.Deny) list.AddRange(["read:*", "glob:*", "grep:*"]);
        if (p.Write == PermissionLevel.Deny) list.Add("edit:*");
        if (p.Commands == PermissionLevel.Deny) list.Add("shell:*");
        if (p.Network == PermissionLevel.Deny) list.AddRange(["webfetch:*", "websearch:*"]);
        if (p.Commands != PermissionLevel.Deny)
        {
            if (p.GitPush == PermissionLevel.Deny) list.Add("shell:git push *");
            if (p.GitCommit == PermissionLevel.Deny) list.Add("shell:git commit *");
        }
        return list;
    }

    /// <summary>Relative paths are resolved against the first session directory. A path that cannot be resolved counts as outside.</summary>
    private static bool IsInside(IReadOnlyList<string> directories, string path)
    {
        if (directories.Count == 0 || string.IsNullOrWhiteSpace(path)) return false;
        try { return PathCanonicalizer.IsWithinAny(directories, Path.GetFullPath(path, Path.GetFullPath(directories[0]))); } catch (Exception) { return false; }
    }
}
