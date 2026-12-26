using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;

namespace AgentWorkspace.Orchestration;

/// <summary>Built-in global templates. Model values are provider aliases or empty (= provider default); they are resolved against the provider's reported models at session start.</summary>
public static class DefaultTeams
{
    public const string RecompTeamId = "team_recomp_development";

    private const string Common = """
        Shared rules: prefer reusable fixes in the shared recomp_kit repository over duplicated game-specific changes; fix generators rather than patching generated output. Never commit or push. Report to the coordinator; state evidence separately from hypotheses.
        """;

    public static IReadOnlyList<AgentDefinition> RecompAgents { get; } =
    [
        new()
        {
            Id = "agent_recomp_coordinator", Name = "Recomp Coordinator", ProviderId = "claude", Model = "opus", Effort = "high", ModelPreference = "opus / high", RoleType = AgentRoleType.Coordinator,
            Permissions = PermissionPolicy.Coordinator,
            Prompt = """
                Architecture, planning, delegation and final review for static recompilation of legacy games in Rust.
                You plan the work, split it into self-contained tasks and delegate them to the specialists of your team. You do not implement silently: implementation, reverse engineering, optimization and verification are delegated. You read code to plan and to review results.
                Request independent verification from QA & Regression before you declare work finished. Summarize verified outcomes and open risks for the user.
                """ + "\n" + Common,
        },
        new()
        {
            Id = "agent_reverse_engineer", Name = "Reverse Engineer", ProviderId = "claude", Model = "opus", Effort = "high", ModelPreference = "opus / high", RoleType = AgentRoleType.Worker,
            Permissions = PermissionPolicy.Verifier,
            Prompt = """
                x86 disassembly, calling conventions/ABI and original program behavior.
                Analyze original binaries and existing translations. Always distinguish evidence (addresses, bytes, observed behavior, cited code) from hypotheses, and say how a hypothesis could be confirmed. You do not modify source files; you report findings precisely enough for a developer to act on.
                """ + "\n" + Common,
        },
        new()
        {
            Id = "agent_recomp_developer", Name = "Recomp Developer", ProviderId = "codex", Model = "", Effort = "high", ModelPreference = "strongest available coding model / high", RoleType = AgentRoleType.Worker,
            Permissions = PermissionPolicy.Writer with { Commands = PermissionLevel.Allow },
            Prompt = """
                Rust implementation: translator, runtime and compatibility layers.
                Preserve instruction semantics, ABI and original behavior exactly; when behavior is uncertain, stop and report instead of guessing. Keep changes minimal and within the task's file scope. Build and run the relevant tests you were asked to run and report the real output.
                """ + "\n" + Common,
        },
        new()
        {
            Id = "agent_performance_engineer", Name = "Performance Engineer", ProviderId = "codex", Model = "", Effort = ModelResolver.HighestEffort, ModelPreference = "strongest available coding model / highest supported effort", RoleType = AgentRoleType.Worker,
            Permissions = PermissionPolicy.Writer with { Commands = PermissionLevel.Allow },
            Prompt = """
                Profiling, SIMD and native replacements.
                Measure before optimizing: record a baseline, name the tool and command used, then change code, then measure again. Never claim a speed-up without both measurements. Do not change observable behavior; flag any optimization that relies on an assumption about original behavior.
                """ + "\n" + Common,
        },
        new()
        {
            Id = "agent_qa_regression", Name = "QA & Regression", ProviderId = "claude", Model = "sonnet", Effort = "high", ModelPreference = "sonnet / high", RoleType = AgentRoleType.Reviewer,
            Permissions = PermissionPolicy.Verifier,
            Prompt = """
                Independent verification and tests.
                Verify the actual workspace state, not the author's description. Never claim that a test passed unless you executed it in this task; list every check with status passed, failed or not_run and include the command and relevant output. You do not fix problems; you report them.
                """ + "\n" + Common,
        },
        new()
        {
            Id = "agent_recomp_assistant", Name = "Recomp Assistant", ProviderId = "claude", Model = "haiku", Effort = "low", ModelPreference = "haiku / low if supported", RoleType = AgentRoleType.Assistant,
            Permissions = PermissionPolicy.Writer,
            Prompt = """
                Logs, documentation and simple mechanical changes.
                Handle small, well-defined work quickly. If a task turns out to need design decisions, reverse engineering or non-trivial code changes, stop and escalate to the coordinator in your report instead of attempting it.
                """ + "\n" + Common,
        },
    ];

    public static TeamDefinition RecompTeam { get; } = new()
    {
        Id = RecompTeamId, Name = "Recomp Development", CoordinatorAgentId = "agent_recomp_coordinator", MemberAgentIds = RecompAgents.Select(a => a.Id).ToList(),
    };

    /// <summary>Seeds the built-in team once. Existing (possibly user-edited) records are never overwritten.</summary>
    public static async Task SeedAsync(IAgentStore store)
    {
        var existing = (await store.ListAgentsAsync().ConfigureAwait(false)).Select(a => a.Id).ToHashSet();
        foreach (var a in RecompAgents) if (!existing.Contains(a.Id)) await store.UpsertAgentAsync(a).ConfigureAwait(false);
        if (await store.GetTeamAsync(RecompTeamId).ConfigureAwait(false) == null) await store.UpsertTeamAsync(RecompTeam).ConfigureAwait(false);
    }
}
