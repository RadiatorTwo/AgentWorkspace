using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;

namespace AgentWorkspace.Orchestration;

public sealed record RolesDocument
{
    public const string FormatId = "agentworkspace.roles/v1";
    public string Format { get; init; } = FormatId;
    public IReadOnlyList<AgentDefinition> Agents { get; init; } = [];
    public IReadOnlyList<TeamDefinition> Teams { get; init; } = [];
}

public sealed record ImportResult(IReadOnlyList<AgentDefinition> Agents, IReadOnlyList<TeamDefinition> Teams, IReadOnlyList<string> Errors);

/// <summary>Import/export of role and team definitions. Imported documents are untrusted input and fully validated.</summary>
public static class RolesExchange
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true, PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static string Export(IEnumerable<AgentDefinition> agents, IEnumerable<TeamDefinition> teams)
    {
        var list = agents.ToList();
        // Project overrides are bound to a local project ID and are not portable.
        return JsonSerializer.Serialize(new RolesDocument { Agents = list.Where(a => !AgentOverrides.IsOverride(a)).ToList(), Teams = teams.ToList() }, Options);
    }

    /// <summary>
    /// Parses and validates a document. With <paramref name="keepIds"/> false every agent and team receives a new ID
    /// (references are remapped), so an import can never overwrite existing definitions.
    /// </summary>
    public static ImportResult Import(string json, IReadOnlyCollection<string> knownProviderIds, bool keepIds)
    {
        var errors = new List<string>();
        RolesDocument? doc;
        try { doc = JsonSerializer.Deserialize<RolesDocument>(json, Options); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException) { return new([], [], ["Not a valid roles document: " + ex.Message]); }
        if (doc == null || doc.Format != RolesDocument.FormatId) return new([], [], [$"Unsupported format (expected '{RolesDocument.FormatId}')."]);

        var map = new Dictionary<string, string>();
        var agents = new List<AgentDefinition>();
        foreach (var a in doc.Agents ?? [])
        {
            if (a == null || string.IsNullOrWhiteSpace(a.Id) || string.IsNullOrWhiteSpace(a.Name)) { errors.Add("An agent without id or name was skipped."); continue; }
            if (map.ContainsKey(a.Id)) { errors.Add($"Duplicate agent id '{a.Id}' was skipped."); continue; }
            if (!knownProviderIds.Contains(a.ProviderId ?? "")) { errors.Add($"Agent '{a.Name}': unknown provider '{a.ProviderId}'."); continue; }
            if (a.Permissions == null) { errors.Add($"Agent '{a.Name}': missing permissions."); continue; }
            if (!Enum.IsDefined(a.RoleType) || !Enum.IsDefined(a.Priority) || Enum.GetValues<PermissionCategory>().Any(c => !Enum.IsDefined(a.Permissions.Get(c)))) { errors.Add($"Agent '{a.Name}': invalid role type or permission level."); continue; }
            var id = keepIds ? a.Id : Ids.New("agent");
            map[a.Id] = id;
            agents.Add(a with { Id = id, ProjectId = null, TemplateId = null, MaxConcurrency = Math.Clamp(a.MaxConcurrency, 1, 16), Model = a.Model ?? "", Effort = a.Effort ?? "", Prompt = a.Prompt ?? "", ModelPreference = a.ModelPreference ?? "", Fallbacks = AgentFallback.Normalize(a.Fallbacks) });
        }
        var teams = new List<TeamDefinition>();
        foreach (var t in doc.Teams ?? [])
        {
            if (t == null || string.IsNullOrWhiteSpace(t.Id) || string.IsNullOrWhiteSpace(t.Name)) { errors.Add("A team without id or name was skipped."); continue; }
            var members = (t.MemberAgentIds ?? []).ToList();
            if (members.Any(m => !map.ContainsKey(m)) || !map.ContainsKey(t.CoordinatorAgentId ?? "")) { errors.Add($"Team '{t.Name}' references agents that are not part of the document."); continue; }
            var team = t with { Id = keepIds ? t.Id : Ids.New("team"), CoordinatorAgentId = map[t.CoordinatorAgentId!], MemberAgentIds = members.Select(m => map[m]).ToList() };
            if (team.Validate(agents) is { } problem) { errors.Add($"Team '{t.Name}': {problem}"); continue; }
            teams.Add(team);
        }
        return new(agents, teams, errors);
    }
}

/// <summary>Exports a session's persisted history (already redacted when it was stored).</summary>
public static class SessionExporter
{
    public static string ToMarkdown(AgentSessionRecord session, string agentName, string projectName, IEnumerable<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {session.Title}").AppendLine();
        sb.AppendLine($"- Project: {projectName}").AppendLine($"- Agent: {agentName} ({session.ProviderId}{(session.Model.Length > 0 ? ", " + session.Model : "")}{(session.Effort.Length > 0 ? ", effort " + session.Effort : "")})");
        sb.AppendLine($"- Kind: {session.Kind}").AppendLine($"- Created: {session.CreatedAt:u}").AppendLine();
        foreach (var m in messages)
        {
            var who = m.Role switch { MessageRole.User => "User", MessageRole.Assistant => agentName, MessageRole.Orchestrator => "Orchestrator", MessageRole.Tool => "Tool", _ => "System" };
            sb.AppendLine($"## {who} — {m.CreatedAt:u}{(m.Kind is "message" ? "" : $" ({m.Kind})")}").AppendLine();
            sb.AppendLine(m.Text.TrimEnd()).AppendLine();
        }
        return sb.ToString();
    }

    public static string ToJson(AgentSessionRecord session, IEnumerable<ChatMessage> messages) =>
        JsonSerializer.Serialize(new { format = "agentworkspace.session/v1", session, messages }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) } });
}
