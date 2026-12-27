using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Mcp;

namespace AgentWorkspace.Providers.OpenCode;

/// <summary>Maps the permission policy onto OpenCode policy entries and classifies its permission requests.</summary>
public static class OpenCodePolicy
{
    /// <summary>
    /// OpenCode's own tools and the request kind it reports for each, read from the 2.6.7 binary. Any other name (MCP servers, plugins) is rejected:
    /// a server chooses its own tool names, and OpenCode maps some of those to harmless-looking kinds.
    /// "subagent" is left out on purpose: child sessions use their own agent's rules, which allow shell without asking.
    /// </summary>
    private static readonly Dictionary<string, string> BuiltInTools = new(StringComparer.Ordinal)
    {
        ["shell"] = "execute",
        ["read"] = "read", ["glob"] = "search", ["grep"] = "search",
        ["edit"] = "edit", ["write"] = "edit", ["patch"] = "edit",
        ["webfetch"] = "fetch", ["websearch"] = "other",
        // No effect outside the session. Classified as reads, because a rejected request ends the whole turn.
        ["todowrite"] = "other", ["question"] = "other", ["skill"] = "other",
    };

    public static EffectivePolicy Describe(PermissionPolicy p)
    {
        const string denied = "OpenCode policy entry denies the tool; the host also rejects the request.";
        const string hostOnly = "The host rejects the request; OpenCode itself has no rule for this category.";
        const string shellPaths = " This covers file tools only: a shell command is classified as Commands, whatever paths it touches.";
        const string gated = "OpenCode asks the host before every action; the host answers from this policy.";
        EffectivePermission Item(PermissionCategory c) => p.Get(c) == PermissionLevel.Deny
            ? new(c, PermissionLevel.Deny, PermissionLevel.Deny, EnforcementKind.Enforced, denied)
            : new(c, p.Get(c), p.Get(c), EnforcementKind.ApprovalGated, gated);
        // DeniedResources has no entry for these categories.
        EffectivePermission HostItem(PermissionCategory c) => p.Get(c) == PermissionLevel.Deny
            ? new(c, PermissionLevel.Deny, PermissionLevel.Deny, EnforcementKind.ApprovalGated, c == PermissionCategory.ExternalDirectories ? hostOnly + shellPaths : hostOnly)
            : Item(c);
        EffectivePermission Git(PermissionCategory c) => p.Commands == PermissionLevel.Deny
            ? new(c, p.Get(c), PermissionLevel.Deny, EnforcementKind.Enforced, denied)
            : new(c, p.Get(c), PermissionPolicy.Min(p.Get(c), p.Commands), EnforcementKind.Advisory, "Pattern match on the command. Not a security boundary.");
        return new(
        [
            Item(PermissionCategory.Read),
            Item(PermissionCategory.Write),
            Item(PermissionCategory.Commands),
            Item(PermissionCategory.Network),
            HostItem(PermissionCategory.ExternalDirectories),
            Git(PermissionCategory.GitCommit),
            Git(PermissionCategory.GitPush),
            HostItem(PermissionCategory.Delegation),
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
        // Exact names: a server the user calls "orchestrator_extra" shares the prefix.
        if (orchestratorMcpName != null && OrchestratorTools.All.Any(t => toolName == $"{orchestratorMcpName}_{t.Name}"))
            return new(PermissionCategory.Delegation, p.Delegation, "orchestrator tool");
        if (toolName == "external_directory")
            return new(PermissionCategory.ExternalDirectories, p.ExternalDirectories, "access outside the session directories");
        if (!BuiltInTools.TryGetValue(toolName, out var expectedKind) || kind != expectedKind)
            return new(PermissionCategory.Commands, PermissionLevel.Deny, $"unrecognised tool {toolName}");
        if (kind == "execute")
        {
            bool push = GitCommandPatterns.Push().IsMatch(command), commit = GitCommandPatterns.Commit().IsMatch(command);
            // Its own reason, so that an "always allow" for one of the two does not cover both.
            if (push && commit) return new(p.GitCommit < p.GitPush ? PermissionCategory.GitCommit : PermissionCategory.GitPush, PermissionPolicy.Min(p.Commands, PermissionPolicy.Min(p.GitPush, p.GitCommit)), "git commit and push");
            if (push) return new(PermissionCategory.GitPush, PermissionPolicy.Min(p.Commands, p.GitPush), "git push");
            if (commit) return new(PermissionCategory.GitCommit, PermissionPolicy.Min(p.Commands, p.GitCommit), "git commit");
            return new(PermissionCategory.Commands, p.Commands, "shell command");
        }
        var decision = kind switch
        {
            "read" or "search" => new Decision(PermissionCategory.Read, p.Read, "file read"),
            "edit" => new Decision(PermissionCategory.Write, p.Write, "file write"),
            _ when kind == "fetch" || toolName == "websearch" => new Decision(PermissionCategory.Network, p.Network, "network access"),
            _ => new Decision(PermissionCategory.Read, p.Read, "session-internal tool"),
        };
        // read, edit, write and patch always target a file: no path means it is unknown, not that it is inside. glob and grep default to the session directory.
        // Its own reason, so that an "always allow" for known outside paths does not cover an unknown one, nor the other way round.
        var pathUnknown = paths.Count == 0 && kind is ("read" or "edit") || paths.Any(string.IsNullOrWhiteSpace);
        return !pathUnknown && paths.All(path => IsInside(sessionDirectories, path))
            ? decision
            : new(PermissionCategory.ExternalDirectories, PermissionPolicy.Min(decision.Level, p.ExternalDirectories), decision.Reason + (pathUnknown ? " without a known path" : " outside the session directories"));
    }

    /// <summary>Resources of the "tool.use" policy entries that hard-deny what the policy denies, plus what no managed session may use.</summary>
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
        // Always denied: child sessions use their own agent's permission rules, which the ask rule on the build agent does not cover.
        // Denied here and not only by the host, because a rejected request ends the whole turn.
        list.Add("subagent:*");
        return list;
    }

    /// <summary>Relative paths are resolved against the first session directory. A path that cannot be resolved counts as outside.</summary>
    private static bool IsInside(IReadOnlyList<string> directories, string path)
    {
        if (directories.Count == 0 || string.IsNullOrWhiteSpace(path)) return false;
        try { return PathCanonicalizer.IsWithinAny(directories, Path.GetFullPath(path, Path.GetFullPath(directories[0]))); } catch (Exception) { return false; }
    }
}
