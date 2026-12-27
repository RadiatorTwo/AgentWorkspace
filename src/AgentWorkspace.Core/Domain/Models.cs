namespace AgentWorkspace.Core.Domain;

public enum AgentRoleType { Coordinator, Worker, Reviewer, Assistant }

/// <summary>Order in which queued tasks of different agents start. The priority of a single task counts first.</summary>
public enum AgentPriority { Low, Normal, High }

/// <summary>One entry of an agent's fallback chain. Empty model or effort = provider default.</summary>
public sealed record AgentFallback(string ProviderId, string Model = "", string Effort = "")
{
    /// <summary>A usable chain from deserialized, untrusted data: entries without a provider are dropped, a missing model or effort becomes "".</summary>
    public static IReadOnlyList<AgentFallback> Normalize(IEnumerable<AgentFallback?>? entries) =>
        (entries ?? []).OfType<AgentFallback>().Where(f => !string.IsNullOrWhiteSpace(f.ProviderId))
            .Select(f => f with { Model = f.Model ?? "", Effort = f.Effort ?? "" }).ToList();
}

/// <summary>A configured agent role. Global templates have ProjectId == null; project overrides set it.</summary>
public sealed record AgentDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string ProviderId { get; init; }
    /// <summary>Model alias or ID as accepted by the provider. Empty = provider default. Never validated against a hardcoded list.</summary>
    public string Model { get; init; } = "";
    /// <summary>Effort value as advertised by the provider for the model. Empty = provider default.</summary>
    public string Effort { get; init; } = "";
    /// <summary>Free-text preference used when Model is empty or unavailable (e.g. "strongest available coding model").</summary>
    public string ModelPreference { get; init; } = "";
    public AgentRoleType RoleType { get; init; } = AgentRoleType.Worker;
    public string Prompt { get; init; } = "";
    public Permissions.PermissionPolicy Permissions { get; init; } = Core.Permissions.PermissionPolicy.ReadOnly;
    public int MaxConcurrency { get; init; } = 1;
    public AgentPriority Priority { get; init; } = AgentPriority.Normal;
    /// <summary>Tasks of this agent start after those of foreground agents and take no global or project slot. The limit of their provider still applies.</summary>
    public bool Background { get; init; }
    /// <summary>A disabled agent gets no tasks and no sessions. It keeps its place in its teams.</summary>
    public bool Enabled { get; init; } = true;
    public string? ProjectId { get; init; }
    public string? TemplateId { get; init; }
    /// <summary>Tried in this order when the provider above is at its usage limit or unreachable.</summary>
    public IReadOnlyList<AgentFallback> Fallbacks { get; init; } = [];
}

public sealed record TeamDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string CoordinatorAgentId { get; init; }
    public IReadOnlyList<string> MemberAgentIds { get; init; } = [];

    /// <summary>Returns null when valid; otherwise a human-readable reason.</summary>
    public string? Validate(IReadOnlyCollection<AgentDefinition> agents)
    {
        if (!MemberAgentIds.Contains(CoordinatorAgentId)) return "The coordinator must be a member of the team.";
        var missing = MemberAgentIds.Where(id => agents.All(a => a.Id != id)).ToList();
        if (missing.Count > 0) return "Unknown agents: " + string.Join(", ", missing);
        if (MemberAgentIds.Distinct().Count() != MemberAgentIds.Count) return "Duplicate team members.";
        return null;
    }
}

public sealed record Project
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>Canonical path of an existing directory. Authoritative; never copied.</summary>
    public required string PrimaryDirectory { get; init; }
    public IReadOnlyList<string> AdditionalDirectories { get; init; } = [];
    public string Group { get; init; } = "";
    public string Instructions { get; init; } = "";
    public string? TeamId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset LastOpenedAt { get; init; }

    public IEnumerable<string> AllDirectories => new[] { PrimaryDirectory }.Concat(AdditionalDirectories);
}

public enum SessionKind { Coordinator, Worker, Direct }

/// <summary>A local chat session with one agent. Local ID is distinct from the provider's session/thread ID.</summary>
public sealed record AgentSessionRecord
{
    public required string Id { get; init; }
    public required string ProjectId { get; init; }
    public required string AgentId { get; init; }
    public required string ProviderId { get; init; }
    public SessionKind Kind { get; init; }
    public string Title { get; init; } = "";
    public string? ProviderSessionId { get; init; }
    public string? ParentSessionId { get; init; }
    public string Model { get; init; } = "";
    public string Effort { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>Busy: a turn is running in the session or one of its workers. UnfinishedTasks: a task of its workflow, or the task a worker session runs, has not reached a final state.</summary>
public enum SessionDeleteOutcome { Deleted, NotFound, Busy, UnfinishedTasks }

/// <param name="DeletedIds">The session and every worker session removed with it; empty unless the outcome is Deleted.</param>
public sealed record SessionDeleteResult(SessionDeleteOutcome Outcome, IReadOnlyList<string> DeletedIds);

public enum MessageRole { User, Assistant, System, Orchestrator, Tool }

public sealed record ChatMessage
{
    public required string Id { get; init; }
    public required string SessionId { get; init; }
    public MessageRole Role { get; init; }
    public string Text { get; init; } = "";
    /// <summary>message | tool_call | tool_result | reasoning | error | task_results</summary>
    public string Kind { get; init; } = "message";
    public string? MetadataJson { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public enum NotificationSeverity { Info, Warning, Error }

public sealed record NotificationRecord
{
    public required string Id { get; init; }
    public NotificationSeverity Severity { get; init; }
    public required string Title { get; init; }
    public string Detail { get; init; } = "";
    public string Source { get; init; } = "";
    public int Count { get; init; } = 1;
    public bool Dismissed { get; init; }
    public DateTimeOffset FirstAt { get; init; }
    public DateTimeOffset LastAt { get; init; }
    public string DedupKey => $"{Severity}|{Source}|{Title}|{Detail}";
}

public static class Ids
{
    public static string New(string prefix) => $"{prefix}_{Guid.CreateVersion7():N}";
}
